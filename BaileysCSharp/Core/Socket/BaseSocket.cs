using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket.Client;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.WAUSync;
using static BaileysCSharp.Core.Utils.JidUtils;
using Google.Protobuf;
using Proto;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text;
using System.Xml.Linq;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Socket
{
    public abstract class BaseSocket : IDisposable
    {
        private string[] Browser = ["Ubuntu", "Chrome", "20.0.04",];
        private NoiseHandler noise;
        private CancellationTokenSource? qrTimerToken;
        private CancellationTokenSource? keepAliveCts;
        private KeepAliveLoop? keepAlive;
        private Task keepAliveTask = Task.CompletedTask;
        private Task qrTask = Task.CompletedTask;
        private SocketConnection? connection;
        private readonly PendingQueries pendingQueries;
        private readonly OfflineBatchRequester offlineBatches;
        private volatile string? currentQrRef;
        private TaskCompletionSource<BinaryNode>? handshakeWaiter;
        private int closedFlag;
        private int connectStarted;
        private int disposed;
        private readonly TaskCompletionSource endCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly TimeSpan EventDrainTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan EndJoinTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan OfflineDrainTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// True once the socket was ended (for any cause). A <see cref="WASocket"/> is single-use: after the close event it is terminal,
        /// calls fail with Boom 428 and <see cref="ConnectAsync"/> throws. Create a new socket (see <see cref="WASocketSupervisor"/>) to reconnect.
        /// </summary>
        public bool IsClosed => Volatile.Read(ref closedFlag) == 1;

        /// <summary>Time of the last inbound frame of the current connection (Baileys <c>lastDateRecv</c>).</summary>
        public DateTime? lastReceived => keepAlive?.LastReceived?.LocalDateTime;
        public KeyPair EphemeralKeyPair { get; set; }

        /// <summary>Difference between the server clock and the local clock in milliseconds, from the <c>t</c> attribute of <c>success</c>/<c>pair-success</c>.</summary>
        public long ServerTimeOffsetMs { get; private set; }

        /// <summary>True while the WebSocket of the current connection is open and not being stopped.</summary>
        public bool IsConnected => connection?.IsOpen ?? false;

        protected Dictionary<string, Func<BinaryNode, Task<bool>>> events = new Dictionary<string, Func<BinaryNode, Task<bool>>>();

        protected SignalRepository Repository { get; set; }
        /// <summary>App-level state lookups, never null (see <see cref="SocketConfig.StateReader"/>).</summary>
        protected ISocketStateReader StateReader => SocketConfig.StateReader ?? NullSocketStateReader.Instance;

        public string UniqueTagId { get; set; }
        private long epoch;
        public long Epoch
        {
            get => Interlocked.Read(ref epoch);
            set => Interlocked.Exchange(ref epoch, value);
        }
        public bool SendActiveReceipts { get; set; }
        private bool DidStartBuffer { get; set; }

        public ILogger Logger { get; }
        public EventEmitter EV { get; set; }
        /// <summary>The event emitter through its Baileys-style interface (<c>On</c>, <c>Process</c>, <c>Buffer</c>/<c>Flush</c>, <c>BeginBuffer</c>).</summary>
        public IEventEmitter Ev => EV;
        public AuthenticationCreds? Creds { get; set; }
        public SocketConfig SocketConfig { get; }
        /// <summary>
        /// The key store the socket works with: <c>TransactionalSignalKeyStore(CacheableSignalKeyStore(config.Auth.Keys))</c>, the same
        /// stack Baileys builds in <c>makeSocket</c>. The store supplied through <see cref="SocketConfig.Auth"/> stays owned by the caller.
        /// </summary>
        public ISignalKeyStoreWithTransaction Keys { get; }

        private TimeProvider Time => SocketConfig.TimeProvider;

        internal PreKeyUploader PreKeys { get; }

        /// <summary>
        /// Ends the connection if it is still running (waits up to 10 s for the close to complete) and releases what the socket created
        /// itself (event emitter, store, signal repository, transport). Objects supplied through <see cref="SocketConfig"/> (keys, logger, auth)
        /// belong to the caller and are never disposed. Calling it again, or after the socket was closed, does not emit another close event.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>Derived sockets override this (calling the base first) instead of hiding <see cref="Dispose()"/>.</summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }

            // idempotent: a no-op when the socket was already closed
            var end = EndAsync(new Boom("Connection closed", new BoomData(428)));
            try
            {
                end.Wait(DisposeWaitTimeout);
            }
            catch (Exception ex)
            {
                Logger.Debug(new { ex.Message }, "error while ending the connection in Dispose");
            }

            connection?.Dispose();
            qrTimerToken?.Dispose();
            keepAliveCts?.Dispose();

            Repository.Dispose();
            EV.Dispose();
            events.Clear();
        }

        /// <summary>Ends the connection. With <paramref name="waitForClose"/> it waits (up to 10 s) for the close to complete.</summary>
        public void EndConnection(bool waitForClose = false)
        {
            var end = EndAsync(new Boom("Connection closed", new BoomData(428)));

            if (waitForClose)
            {
                end.Wait(DisposeWaitTimeout);
            }
        }

        internal static string NextMessageTag(string prefix, ref long counter)
        {
            return $"{prefix}{Interlocked.Increment(ref counter) - 1}";
        }

        public string GenerateMessageTag()
        {
            return NextMessageTag(UniqueTagId, ref epoch);
        }

        private string GenerateMdTagPrefix()
        {
            var bytes = KeyHelper.RandomBytes(4);
            return $"{BitConverter.ToUInt16(bytes)}.{BitConverter.ToUInt16(bytes, 2)}-";
        }

        public BaseSocket([NotNull] SocketConfig config)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            SocketConfig = config;
            EV = new EventEmitter(config.Logger, config.TimeProvider);
            Creds = config.Auth.Creds;
            Logger = config.Logger;
            Keys = new TransactionalSignalKeyStore(new CacheableSignalKeyStore(config.Auth.Keys, config.Logger), config.Logger, config.TransactionOpts);
            pendingQueries = new PendingQueries(id => Logger.Warn(new { msgId = id }, "duplicate response for in-flight query tag (later response dropped)"));
            offlineBatches = new OfflineBatchRequester(node => SendNodeAsync(node), () => !IsClosed && IsConnected, Time, Logger);
            PreKeys = new PreKeyUploader(Creds, Keys, (node, ct) => QueryAsync(node, null, ct), () => EV.Emit(EmitType.Update, Creds), GenerateMessageTag, Time, Logger, () => IsConnected && !IsClosed);

            InitStores();
            events["CB:xmlstreamend"] = StreamEnd;
            events["CB:iq,type:set,pair-device"] = OnPairDevice;
            events["CB:iq,,pair-success"] = OnPairSuccess;
            events["CB:success"] = OnSuccess;
            events["CB:stream:error"] = OnStreamError;
            events["CB:failure"] = OnFailure;
            events["CB:ib,,downgrade_webclient"] = DowngradeWebClient;
            events["CB:ib,,edge_routing"] = EdgeRouting;
            events["CB:ib,,offline_preview"] = OfflinePreview;
            events["CB:ib,,offline"] = HandleOfflineSyncDone;
            events["CB:notification,type:companion_reg_refresh"] = OnCompanionRegRefresh;
        }

        private Task<bool> EdgeRouting(BinaryNode node)
        {
            var edgeRoutingNode = GetBinaryNodeChild(node, "edge_routing");
            var routingInfo = GetBinaryNodeChild(edgeRoutingNode, "routing_info");
            if (routingInfo?.content != null)
            {
                Creds.RoutingInfo = routingInfo.ToByteArray();
                EV.Emit(EmitType.Update, Creds);
            }

            return Task.FromResult(true);
        }

        private async Task<bool> OfflinePreview(BinaryNode node)
        {
            // only the counts of the preview (not the whole node) are logged
            Logger.Info(new { attrs = GetBinaryNodeChild(node, "offline_preview")?.attrs }, "offline preview received");
            // keeps requesting batches until the offline end marker (see OfflineBatchRequester); a failed first request is retried, not thrown
            await offlineBatches.StartAsync().ConfigureAwait(false);
            return true;
        }

        /// <summary>Completes when stanzas flagged <c>offline</c> that were queued so far have been processed (see <see cref="MessagesReceiveSocket"/>).</summary>
        protected virtual Task WaitForOfflineNodesAsync() => Task.CompletedTask;

        private async Task<bool> HandleOfflineSyncDone(BinaryNode node)
        {
            offlineBatches.Stop();

            // the offline backlog is processed on its own loop: the buffer must not be flushed before it is worked off
            try
            {
                await WaitForOfflineNodesAsync().WaitAsync(OfflineDrainTimeout, Time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Logger.Warn("offline nodes were not processed in time, continuing");
            }

            var child = GetBinaryNodeChild(node, "offline");
            var offlineNotifs = child?.getattr("count").ToUInt32();
            Logger.Info($"handled {offlineNotifs} offline messages/notifications");

            if (DidStartBuffer)
            {
                EV.Flush();
                Logger.Trace("flushed events for initial buffer");
            }

            EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { ReceivedPendingNotifications = true });

            return true;
        }

        #region Keep alive

        private void StartKeepAliveRequest(SocketConnection conn)
        {
            keepAliveCts?.Cancel();
            keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(conn.Token);
            if (keepAlive != null)
            {
                keepAliveTask = keepAlive.Start(keepAliveCts.Token);
            }
            if (IsClosed)
            {
                // closed while the handshake was finishing
                keepAliveCts.Cancel();
            }
        }

        private KeepAliveLoop CreateKeepAlive(SocketConnection conn)
        {
            return new KeepAliveLoop(
                TimeSpan.FromMilliseconds(SocketConfig.KeepAliveIntervalMs),
                Time,
                ping: () => Query(new BinaryNode("iq")
                {
                    attrs = new Dictionary<string, string>
                    {
                        { "id", GenerateMessageTag() },
                        { "to", S_WHATSAPP_NET },
                        { "type", "get" },
                        { "xmlns", "w:p" }
                    },
                    content = new BinaryNode[] { new BinaryNode() { tag = "ping", attrs = new Dictionary<string, string>() { } } }
                }),
                onTimeout: ex => End(ex),
                isOpen: () => conn.IsOpen,
                logger: Logger);
        }

        #endregion

        #region Receiving

        /// <summary>Runs inline on the reader loop for every decoded frame; must never block. Returns true when the frame is fully consumed.</summary>
        private bool OnInlineFrame(BinaryNode node)
        {
            // reset ping timeout
            keepAlive?.NotifyReceived();

            if (node.tag == "handshake")
            {
                Interlocked.Exchange(ref handshakeWaiter, null)?.TrySetResult(node);
                return true;
            }

            // an inline hook that throws must not end the connection (only an undecodable frame does) nor drop the frame
            try
            {
                // query responses complete on the reader (continuations run asynchronously), so a slow handler can never starve them
                pendingQueries.TryComplete(node);
                // the offline catch-up asks for the next batch when the stanzas flagged offline stop arriving
                offlineBatches.NoteStanza(node);
            }
            catch (Exception ex)
            {
                Logger.Error(new { err = ex.Message, node.tag }, "error in handling received frame");
            }
            return false;
        }

        /// <summary>
        /// Ordered dispatcher body: every handler registered for any matching pattern is awaited, in Baileys' resolution order.
        /// A throwing handler is logged and does not prevent the other handlers or later frames from running.
        /// </summary>
        private async Task DispatchAsync(BinaryNode frame)
        {
            if (Logger.Level == LogLevel.Trace)
            {
                Logger.Trace(new { xml = frame }, "recv send");
            }

            var anyTriggered = false;
            foreach (var key in GetHandlerKeys(frame))
            {
                if (events.TryGetValue(key, out var handler))
                {
                    anyTriggered = true;
                    try
                    {
                        await handler(frame).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        OnUnexpectedError(ex, key);
                    }
                }
            }

            if (!anyTriggered && Logger.Level == LogLevel.Debug)
            {
                Logger.Debug(new { unhandled = true, msgId = frame.getattr("id"), fromMe = false, frame }, "communication recv");
            }
        }

        /// <summary>Handler lookup keys in the order of Baileys socket.ts (onMessageReceived).</summary>
        internal static IEnumerable<string> GetHandlerKeys(BinaryNode frame)
        {
            var l0 = frame.tag;
            var l1 = frame.attrs ?? new Dictionary<string, string>();
            var l2 = frame.content is BinaryNode[] { Length: > 0 } children ? children[0].tag : "";

            foreach (var item in l1)
            {
                yield return $"{DEF_CALLBACK_PREFIX}{l0},{item.Key}:{item.Value},{l2}";
                yield return $"{DEF_CALLBACK_PREFIX}{l0},{item.Key}:{item.Value}";
                yield return $"{DEF_CALLBACK_PREFIX}{l0},{item.Key}";
            }
            yield return $"{DEF_CALLBACK_PREFIX}{l0},,{l2}";
            yield return $"{DEF_CALLBACK_PREFIX}{l0}";
        }

        #endregion

        #region Frame Events

        /// <summary>Stream error code after which WhatsApp Web logs out (WAWebHandleStreamError).</summary>
        private const int StreamErrorLogoutCode = 516;

        /// <summary>
        /// Port of Baileys getErrorCodeFromStreamError (WAWebHandleStreamError): a <c>&lt;conflict&gt;</c> child wins (replaced is 440, other types 401),
        /// then the <c>code</c> attribute (516 is 401, others pass through), else 408.
        /// </summary>
        internal static (string reason, int statusCode) GetErrorCodeFromStreamError(BinaryNode node)
        {
            var conflictNode = GetBinaryNodeChild(node, "conflict");
            var reasonNode = conflictNode ?? GetAllBinaryNodeChildren(node).FirstOrDefault();
            var reason = reasonNode?.tag ?? "unknown";

            int statusCode;
            if (conflictNode != null)
            {
                // a <conflict> wins over the code attribute, wherever it is among the children: "replaced" means another client took over,
                // any other type is device_removed in WA Web (credentials cleared, logged out)
                statusCode = conflictNode.getattr("type") == "replaced"
                    ? (int)DisconnectReason.ConnectionReplaced
                    : (int)DisconnectReason.LoggedOut;
            }
            else if (node.attrs != null && node.attrs.TryGetValue("code", out var code) && !string.IsNullOrEmpty(code))
            {
                statusCode = int.TryParse(code, out var parsed) ? parsed : (int)DisconnectReason.ConnectionLost;
                if (statusCode == StreamErrorLogoutCode)
                {
                    statusCode = (int)DisconnectReason.LoggedOut;
                }
            }
            else
            {
                // only closes the socket in WA Web, the credentials are fine
                statusCode = (int)DisconnectReason.ConnectionLost;
            }

            if (statusCode == (int)DisconnectReason.RestartRequired)
            {
                reason = "restart required";
            }
            return (reason, statusCode);
        }

        private Task<bool> OnStreamError(BinaryNode node)
        {
            var reasonNode = GetAllBinaryNodeChildren(node).FirstOrDefault();
            var (reason, statusCode) = GetErrorCodeFromStreamError(node);
            Logger.Error(new { reasonNode, fullErrorNode = node }, "stream errored out");

            End(new Boom($"Stream Errored ({reason})", new BoomData(statusCode, (reasonNode ?? node).attrs)));
            return Task.FromResult(true);
        }

        // stream fail, possible logout
        private Task<bool> OnFailure(BinaryNode node)
        {
            var reason = int.TryParse(node.getattr("reason"), out var parsed) ? parsed : 500;
            End(new Boom("Connection Failure", new BoomData(reason, node.attrs)));
            return Task.FromResult(true);
        }

        private Task<bool> DowngradeWebClient(BinaryNode node)
        {
            End(new Boom("Multi-device beta not joined", new BoomData(DisconnectReason.MultideviceMismatch)));
            return Task.FromResult(true);
        }

        private async Task<bool> OnPairDevice(BinaryNode message)
        {
            var iq = new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>()
                {
                    {"to",Constants.S_WHATSAPP_NET },
                    {"type","result" },
                    {"id", message.attrs["id"] }
                },
            };

            await SendNodeAsync(iq).ConfigureAwait(false);

            var pairDeviceNode = GetBinaryNodeChild(message, "pair-device");
            var refNodes = new Queue<BinaryNode>(GetBinaryNodeChildren(pairDeviceNode, "ref"));

            qrTimerToken?.Cancel();
            qrTimerToken = new CancellationTokenSource();

            // the QR rotation takes minutes: it must not occupy the ordered dispatcher (pair-success arrives meanwhile)
            qrTask = RunQrLoopAsync(refNodes, qrTimerToken.Token);
            return true;
        }

        /// <summary>
        /// Baileys <c>requestPairingCode</c>: starts a pairing-code login (link with a phone number instead of scanning a QR) and returns the
        /// 8-character code the user types into WhatsApp (Linked devices, Link with phone number instead).
        /// </summary>
        /// <remarks>
        /// The socket still emits QR codes as usual: nothing is switched off. Request the code once the connection has reached the point where
        /// the server wants a pairing, i.e. when the first <c>connection.update</c> with a <c>Qr</c> arrives (the QR is then simply ignored), and
        /// only when <c>Creds.Registered</c> is false. Typical use:
        /// <code>
        /// socket.EV.Connection.Update += async (_, update) =>
        /// {
        ///     if (update.QR != null &amp;&amp; !socket.Creds!.Registered)
        ///         Console.WriteLine("Pairing code: " + await socket.RequestPairingCode("27123456789"));
        /// };
        /// </code>
        /// When the user enters the code the primary device sends a <c>link_code_companion_reg</c> notification; the library answers it
        /// (<c>companion_finish</c>) and the normal <c>pair-success</c> flow completes the login. The creds (<c>pairingCode</c>, <c>me</c>,
        /// later <c>advSecretKey</c>) change, so persist them through the creds update event as always.
        /// </remarks>
        /// <param name="phoneNumber">The phone number with country code, digits only (a leading + and separators are removed).</param>
        /// <param name="customPairingCode">Optional own code, exactly 8 characters; a random Crockford code is generated when null.</param>
        public async Task<string> RequestPairingCode(string phoneNumber, string? customPairingCode = null)
        {
            if (Creds == null)
            {
                throw new InvalidOperationException("No credentials");
            }
            var digits = new string((phoneNumber ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length == 0)
            {
                throw new ArgumentException("A phone number is required", nameof(phoneNumber));
            }
            if (customPairingCode != null)
            {
                PairingCodeUtils.ValidateCustomPairingCode(customPairingCode);
            }

            var pairingCode = customPairingCode ?? PairingCodeUtils.GeneratePairingCode();
            var creds = Creds;
            var previousMe = creds.Me;
            var previousPairingCode = creds.PairingCode;
            var me = PairingCodeUtils.BuildPairingMe(digits);
            creds.PairingCode = pairingCode;
            creds.Me = me;
            EV.Emit(EmitType.Update, creds);

            // companion_hello is an RPC in WA Web (WASmaxMdCompanionHelloRPC): wait for the reply, so a refused request (bad-request,
            // rate-overlimit, ...) throws instead of returning a code that can never link
            try
            {
                await QueryAsync(PairingCodeUtils.BuildCompanionHello(creds, SocketConfig.Browser, GenerateMessageTag())).ConfigureAwait(false);
            }
            catch
            {
                // without this the next connection would see creds.me and log in with credentials that were never registered.
                // Leave the creds alone if a later call has replaced them.
                if (creds.PairingCode == pairingCode && ReferenceEquals(creds.Me, me))
                {
                    creds.PairingCode = previousPairingCode;
                    creds.Me = previousMe;
                    EV.Emit(EmitType.Update, creds);
                }
                throw;
            }

            return pairingCode;
        }

        /// <summary>
        /// Before pairing the server can retire the registration material the companion advertises (WAWebHandleCompanionReqRefreshNotification):
        /// accepted with a <c>companion_reg_refresh</c> or <c>pair-device-rotate-qr</c> child, it rotates the adv secret and re-renders the QR on
        /// screen with the same ref (no ref is spent). A session that already has <c>creds.me</c> (paired, or a pairing-code link in progress)
        /// keeps its secret. The notification itself is acked by the notification handler, which works without <c>creds.me</c>.
        /// </summary>
        private Task<bool> OnCompanionRegRefresh(BinaryNode node)
        {
            if (GetBinaryNodeChild(node, "companion_reg_refresh") == null && GetBinaryNodeChild(node, "pair-device-rotate-qr") == null)
            {
                Logger.Warn(new { node.attrs }, "companion_reg_refresh without an expected child, ignoring");
                return Task.FromResult(true);
            }

            var creds = Creds!;
            if (creds.Me != null)
            {
                Logger.Debug("ignoring companion_reg_refresh: pairing already completed or in progress");
                return Task.FromResult(true);
            }

            creds.AdvSecretKey = KeyHelper.RandomBytes(32).ToBase64();
            EV.Emit(EmitType.Update, creds);
            Logger.Info("rotated adv secret on companion_reg_refresh");
            RefreshPairingQr();
            return Task.FromResult(true);
        }

        /// <summary>Re-renders the pairing QR of the ref on screen (set while a QR flow is live on this connection).</summary>
        private void RefreshPairingQr()
        {
            var @ref = currentQrRef;
            if (@ref != null && IsConnected)
            {
                RenderQr(@ref);
            }
        }

        // the adv secret is read per render: companion_reg_refresh rotates it while a QR is shown
        private void RenderQr(string @ref)
        {
            var creds = Creds!;
            var qr = string.Join(",", @ref, creds.NoiseKey.Public.ToBase64(), creds.SignedIdentityKey.Public.ToBase64(), creds.AdvSecretKey);
            EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { Qr = qr });
        }

        /// <summary>Baileys: <c>qrTimeout || 60_000</c> for the first QR, <c>qrTimeout || 20_000</c> for the following ones.</summary>
        internal static int QrLifetimeMs(int configured, bool first) => configured > 0 ? configured : (first ? 60000 : 20000);

        private async Task RunQrLoopAsync(Queue<BinaryNode> refNodes, CancellationToken token)
        {
            try
            {
                // Baileys: qrMs = qrTimeout || 60_000 for the first QR, qrTimeout || 20_000 for the following ones
                var qrTimeout = QrLifetimeMs(SocketConfig.QrTimeout, first: true);
                while (!token.IsCancellationRequested)
                {
                    if (!IsConnected)
                        return;

                    if (refNodes.TryDequeue(out var refNode))
                    {
                        var @ref = Encoding.UTF8.GetString(refNode.ToByteArray());
                        currentQrRef = @ref;
                        RenderQr(@ref);
                    }
                    else
                    {
                        End(new Boom("QR refs attempts ended", new BoomData(DisconnectReason.TimedOut)));
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(qrTimeout), Time, token).ConfigureAwait(false);
                    qrTimeout = QrLifetimeMs(SocketConfig.QrTimeout, first: false);
                }
            }
            catch (OperationCanceledException)
            {
                // pairing finished or connection closed
            }
            catch (Exception ex)
            {
                OnUnexpectedError(ex, "qr loop");
            }
        }

        private async Task<bool> OnPairSuccess(BinaryNode node)
        {
            Logger.Debug("pair success recv");
            try
            {
                UpdateServerTimeOffset(node);
                var reply = ValidateConnectionUtil.ConfigureSuccessfulPairing(Creds, node);

                Logger.Info(Creds, "pairing configured successfully, expect to restart the connection...");

                EV.Emit(EmitType.Update, Creds);

                EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { Qr = null, IsNewLogin = true });

                await SendNodeAsync(reply).ConfigureAwait(false);
                SendUnifiedSession();
            }
            catch (Exception error)
            {
                Logger.Info(new { trace = error.StackTrace }, "error in pairing");
                End(error as Boom ?? new Boom(error.Message, new BoomData(DisconnectReason.BadSession)));
            }
            return true;
        }

        private async Task<bool> OnSuccess(BinaryNode node)
        {
            try
            {
                UpdateServerTimeOffset(node);
                await PreKeys.UploadPreKeysToServerIfRequiredAsync().ConfigureAwait(false);
                await SendPassiveIq("active").ConfigureAwait(false);

                // after a successful login, validate our key bundle against the server
                try
                {
                    await DigestKeyBundle().ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Logger.Warn(new { e.Message }, "failed to run digest after login");
                }
            }
            catch (Exception err)
            {
                // Baileys only warns here: the login itself succeeded, so the connection still opens (a dead transport surfaces as a close)
                Logger.Warn(new { err.Message }, "failed to send initial passive iq");
            }

            if (IsClosed)
            {
                return true;
            }

            Logger.Info("opened connection to WA");
            // will never happen in all likelihood, but just in case WA sends success on the first try
            try { qrTimerToken?.Cancel(); } catch (ObjectDisposedException) { }

            var lid = node.getattr("lid");
            if (Creds?.Me != null && !string.IsNullOrEmpty(lid))
            {
                Creds.Me.LID = lid;
                EV.Emit(EmitType.Update, Creds);
            }

            EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { Connection = WAConnectionState.Open });
            SendUnifiedSession();

            if (!string.IsNullOrEmpty(lid) && Creds?.Me != null)
            {
                _ = Task.Run(() => StoreOwnLidMappingAsync(lid));
            }
            return true;
        }

        /// <summary>
        /// Tail of Baileys' <c>CB:success</c> handler: stores our own PN to LID mapping, our own device list (the <c>device-list</c> key,
        /// needed for bulk session migration) and migrates our own PN session to the LID address. Failures are logged only.
        /// </summary>
        internal async Task StoreOwnLidMappingAsync(string myLid)
        {
            var myPn = Creds?.Me?.ID;
            if (string.IsNullOrEmpty(myLid) || string.IsNullOrEmpty(myPn))
            {
                return;
            }

            try
            {
                await Repository.LidMapping.StoreLidPnMappingsAsync([new Events.LidMapping(myPn, myLid)]).ConfigureAwait(false);

                var me = JidDecode(myPn)!;
                await Keys.SetOneAsync(SignalKeyTypes.DeviceList, me.User, new[] { (me.Device ?? 0).ToString() }).ConfigureAwait(false);

                await Repository.MigrateSessionAsync(myPn, myLid).ConfigureAwait(false);
                Logger.Info(new { myPn, myLid }, "Own LID session created successfully");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Error(new { ex.Message, lid = myLid }, "Failed to create own LID session");
            }
        }

        /// <summary>Validates the key bundle on the server; when the server has no digest the pre-keys are uploaded and this throws (Baileys <c>digestKeyBundle</c>).</summary>
        public Task DigestKeyBundle() => PreKeys.DigestKeyBundleAsync();

        /// <summary>Rotates our signed pre-key on the server and persists it in creds (Baileys <c>rotateSignedPreKey</c>).</summary>
        public Task RotateSignedPreKey() => PreKeys.RotateSignedPreKeyAsync();

        /// <summary>Baileys <c>getUnifiedSessionId</c>: <c>(serverNow + 3 days) % 1 week</c> in milliseconds.</summary>
        internal string GetUnifiedSessionId() => UnifiedSession.GetId(Time.GetUtcNow().ToUnixTimeMilliseconds() + ServerTimeOffsetMs);

        /// <summary>Fire-and-forget <c>unified_session</c> telemetry (Baileys <c>sendUnifiedSession</c>); failures are only logged.</summary>
        public void SendUnifiedSession()
        {
            if (!IsConnected)
            {
                return;
            }

            try
            {
                SendNode(UnifiedSession.BuildNode(GetUnifiedSessionId()));
            }
            catch (Exception ex)
            {
                Logger.Debug(new { ex.Message }, "failed to send unified_session telemetry");
            }
        }

        private void UpdateServerTimeOffset(BinaryNode node)
        {
            if (!double.TryParse(node.getattr("t"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            {
                return;
            }

            ServerTimeOffsetMs = (long)(parsed * 1000) - Time.GetUtcNow().ToUnixTimeMilliseconds();
            Logger.Debug(new { offset = ServerTimeOffsetMs }, "calculated server time offset");
        }

        private Task<bool> StreamEnd(BinaryNode node)
        {
            End(new Boom("Connection Terminated by Server", new BoomData(DisconnectReason.ConnectionClosed)));
            return Task.FromResult(true);
        }

        #endregion

        #region Sending

        private byte[] EncodeNode(BinaryNode frame)
        {
            if (Logger.Level == LogLevel.Trace)
            {
                Logger.Trace(new { xml = frame }, "xml send");
            }

            return BufferWriter.EncodeBinaryNode(frame).ToByteArray();
        }

        /// <summary>Sends a binary node and completes when the bytes were handed to the transport. Fails with Boom 428 when the connection is closed.</summary>
        public Task SendNodeAsync(BinaryNode frame, CancellationToken ct = default)
        {
            byte[] buffer;
            try
            {
                buffer = EncodeNode(frame);
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
            return SendRawMessageAsync(buffer, null, ct);
        }

        /// <summary>
        /// Fire-and-forget send (acks, receipts, presence). The node is queued on the single writer so wire order equals call order;
        /// failures (closed connection) are logged, not thrown. Use <see cref="SendNodeAsync"/> when delivery matters.
        /// </summary>
        public void SendNode(BinaryNode frame)
        {
            var buffer = EncodeNode(frame);
            var task = SendRawMessageAsync(buffer);
            if (!task.IsCompletedSuccessfully)
            {
                _ = ObserveSendAsync(task);
            }
        }

        private async Task ObserveSendAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug(new { ex.Message }, "failed to send node");
            }
        }

        /// <summary>Queues bytes on the single writer (Noise encoding happens there, in order). <paramref name="afterEncode"/> runs between encoding and sending.</summary>
        protected Task SendRawMessageAsync(byte[] bytes, Action? afterEncode = null, CancellationToken ct = default)
        {
            var conn = connection;
            if (conn == null || !conn.IsOpen)
            {
                return Task.FromException(PendingQueries.ClosedError());
            }
            return conn.SendAsync(bytes, afterEncode, ct);
        }

        /// <summary>Sends an iq and awaits the response with the same id. Times out after <see cref="SocketConfig.DefaultQueryTimeoutMs"/> (Boom 408) and fails with Boom 428 if the connection closes.</summary>
        public Task<BinaryNode> Query(BinaryNode iq)
        {
            return QueryAsync(iq);
        }

        /// <summary>As Baileys <c>query</c>: a response carrying an <c>error</c> child fails with a <see cref="Boom"/> (code and text from the node).</summary>
        public async Task<BinaryNode> QueryAsync(BinaryNode iq, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (!iq.attrs.TryGetValue("id", out var id))
            {
                iq.attrs["id"] = id = GenerateMessageTag();
            }

            var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(SocketConfig.DefaultQueryTimeoutMs);
            var result = await pendingQueries.QueryAsync(id, () => SendNodeAsync(iq, ct), effectiveTimeout, Time, ct).ConfigureAwait(false);
            AssertNodeErrorFree(result);
            return result;
        }

        /// <summary>The latest media_conn (Baileys <c>mediaConn</c>).</summary>
        public MediaConnInfo CurrentMedia { get; set; }

        private volatile string mediaHost = MediaMessageUtil.DefaultMediaHost;

        /// <summary>Baileys <c>getMediaHost</c>: the per-socket CDN host of the latest media_conn, <see cref="MediaMessageUtil.DefaultMediaHost"/> until one was fetched.</summary>
        public string MediaHost { get => mediaHost; private set => mediaHost = value; }

        /// <summary>Baileys <c>refreshMediaConn</c>: the media_conn (upload auth and hosts), cached for its ttl. Updates <see cref="MediaHost"/>.</summary>
        public async Task<MediaConnInfo> RefreshMediaConn(bool refresh = false)
        {
            if (CurrentMedia == null)
            {
                refresh = true;
            }
            else
            {
                DateTime currentTime = DateTime.Now;
                DateTime fetchDateTime = CurrentMedia.FetchDate;
                var ttlInSeconds = CurrentMedia.Ttl;
                TimeSpan timeDifference = currentTime - fetchDateTime;
                double millisecondsDifference = timeDifference.TotalMilliseconds;
                if (millisecondsDifference > ttlInSeconds * 1000)
                {
                    refresh = true;
                }
            }

            if (refresh)
            {
                var result = await Query(new BinaryNode()
                {
                    tag = "iq",
                    attrs =
                    {
                        { "type","set" },
                        { "xmlns", "w:m" },
                        {"to" , S_WHATSAPP_NET }
                    },
                    content = new BinaryNode[]
                    {
                    new BinaryNode()
                    {
                        tag = "media_conn",
                        attrs = {}
                    }
                    }
                });

                var mediaConnNode = GetBinaryNodeChild(result, "media_conn");
                var hostNodes = GetBinaryNodeChildren(mediaConnNode, "host");
                CurrentMedia = new MediaConnInfo()
                {
                    Auth = mediaConnNode.getattr("auth") ?? "",
                    Ttl = mediaConnNode.getattr("ttl")?.ToUInt64(),
                    FetchDate = DateTime.Now,
                    Hosts = hostNodes.Select(x => new MediaHost
                    {
                        HostName = x.getattr("hostname") ?? "",
                        MaxContentLengthBytes = x.getattr("maxContentLengthBytes").ToUInt32(),
                    }).ToArray()
                };
                if (CurrentMedia.Hosts.Length > 0 && !string.IsNullOrEmpty(CurrentMedia.Hosts[0].HostName))
                {
                    MediaHost = CurrentMedia.Hosts[0].HostName;
                }
                Logger.Debug("fetched media connection");
            }

            return CurrentMedia;
        }

        /// <summary>Baileys <c>wamBuffer</c> (<c>publicWAMBuffer</c>): the analytics buffer callers fill; nothing is sent automatically.</summary>
        public WAM.BinaryInfo WamBuffer { get; } = new();

        /// <summary>Baileys <c>sendWAMBuffer</c>: uploads an encoded WAM buffer (see <see cref="WAM.WamEncoder.EncodeWAM"/>) to the stats endpoint.
        /// Deviation from Baileys v7, which omits type="set" and gets no answer (verified live).</summary>
        public Task<BinaryNode> SendWAMBuffer(byte[] wamBuffer)
            => QueryAsync(BuildSendWAMBufferNode(wamBuffer, GenerateMessageTag(), (long)Math.Round(Time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0, MidpointRounding.AwayFromZero)));

        internal static BinaryNode BuildSendWAMBufferNode(byte[] wamBuffer, string id, long unixSeconds)
        {
            return new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>
                {
                    { "to", S_WHATSAPP_NET },
                    { "id", id },
                    { "xmlns", "w:stats" },
                    { "type", "set" }
                },
                content = new[]
                {
                    new BinaryNode("add") { attrs = new Dictionary<string, string> { { "t", unixSeconds.ToString() } }, content = wamBuffer }
                }
            };
        }

        /// <summary>
        /// Baileys <c>executeUSyncQuery</c>: sends the usync IQ built from <paramref name="query"/> and parses the result with its protocols.
        /// Null when the response is not a <c>result</c>. Throws when the query has no protocol or the server answers with an error.
        /// </summary>
        public async Task<USyncQueryResult?> ExecuteUSyncQueryAsync(USyncQuery query, CancellationToken ct = default)
        {
            var iq = query.BuildIq(GenerateMessageTag());
            var result = await QueryAsync(iq, null, ct).ConfigureAwait(false);
            return query.ParseResult(result);
        }

        /// <summary>
        /// Baileys <c>executeWMexQuery</c>: runs a GraphQL-over-IQ (<c>w:mex</c>) query and returns <c>data[dataPath]</c> (see
        /// <see cref="WMexUtil.ExecuteWMexQuery{T}"/>). Throws a <see cref="Boom"/> for GraphQL errors and unexpected responses.
        /// </summary>
        public Task<T?> ExecuteWMexQuery<T>(object? variables, string queryId, string dataPath, System.Text.Json.JsonSerializerOptions? options = null)
            => WMexUtil.ExecuteWMexQuery<T>(variables, queryId, dataPath, node => Query(node), GenerateMessageTag, options);

        /// <summary>
        /// Baileys <c>fetchAccountReachoutTimelock</c>: fetches the account's restriction state (while active WhatsApp prevents outgoing messages
        /// and calls) and emits it as <c>connection.update</c> <c>reachoutTimeLock</c>.
        /// </summary>
        public async Task<ReachoutTimelockState> FetchAccountReachoutTimelock()
        {
            var queryResult = await ExecuteWMexQuery<ReachoutTimelockFetchResult>(new Dictionary<string, object?>(), QueryIds.REACHOUT_TIMELOCK, XWAPaths.xwa2_fetch_account_reachout_timelock).ConfigureAwait(false);
            var result = ReachoutTimelockFetchResult.ToState(queryResult);
            EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { ReachoutTimeLock = result });
            return result;
        }

        /// <summary>Baileys <c>fetchNewChatMessageCap</c>: the account's new chat limits (quota and usage).</summary>
        public Task<NewChatMessageCapInfo?> FetchNewChatMessageCap()
            => ExecuteWMexQuery<NewChatMessageCapInfo>(
                new Dictionary<string, object?> { ["input"] = new Dictionary<string, object?> { ["type"] = "INDIVIDUAL_NEW_CHAT_MSG" } },
                QueryIds.MESSAGE_CAPPING_INFO,
                XWAPaths.xwa2_message_capping_info);

        /// <summary>
        /// Baileys <c>pnFromLIDUSync</c>: asks the server for the LIDs of phone-number jids (usync <c>lid</c> protocol, background context).
        /// This is the network fallback of <see cref="LidMappingStore"/>.
        /// </summary>
        protected async Task<IReadOnlyList<Events.LidMapping>?> PnToLidUSyncAsync(IReadOnlyList<string> jids)
        {
            var query = new USyncQuery().WithLidProtocol().WithContext("background");
            foreach (var jid in jids)
            {
                if (IsLidUser(jid))
                {
                    Logger.Warn("LID user found in LID fetch call");
                    continue;
                }
                query.WithUser(new USyncUser().WithId(jid));
            }

            if (query.Users.Count == 0)
            {
                return [];
            }

            var result = await ExecuteUSyncQueryAsync(query).ConfigureAwait(false);
            if (result == null)
            {
                return [];
            }

            return result.List.Where(i => !string.IsNullOrEmpty(i.Lid)).Select(i => new Events.LidMapping(i.Id, i.Lid!)).ToList();
        }

        public async Task<byte[]> NextMessage(byte[] bytes)
        {
            if (!IsConnected)
            {
                throw PendingQueries.ClosedError();
            }

            var waiter = new TaskCompletionSource<BinaryNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref handshakeWaiter, waiter)?.TrySetException(PendingQueries.ClosedError());

            await SendRawMessageAsync(bytes).ConfigureAwait(false);

            BinaryNode message;
            try
            {
                message = await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(SocketConfig.ConnectTimeoutMs), Time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw PendingQueries.TimeoutError();
            }
            return message.ToByteArray();
        }

        #endregion

        #region Login Successful

        private async Task SendPassiveIq(string tag)
        {
            var iq = new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>()
                {
                    {"to",Constants.S_WHATSAPP_NET },
                    {"xmlns" ,"passive" },
                    {"type","set" },
                },
                content = new BinaryNode[]
                {
                    new BinaryNode(tag)
                }
            };
            await Query(iq).ConfigureAwait(false);
        }

        /// <summary>Generates and uploads pre-keys; concurrent calls share one in-flight upload with retry and timeout (Baileys <c>uploadPreKeys</c>).</summary>
        protected Task UploadPreKeys(int count = Constants.INITIAL_PREKEY_COUNT) => PreKeys.UploadPreKeysAsync(count);

        #endregion

        #region Pairing

        /** connection handshake */
        public async Task ValidateConnection()
        {
            var conn = connection ?? throw PendingQueries.ClosedError();

            var helloMsg = new HandshakeMessage()
            {
                ClientHello = new HandshakeMessage.Types.ClientHello()
                {
                    Ephemeral = EphemeralKeyPair.Public.ToByteString(),
                }
            };

            Logger.Info(new { Browser, helloMsg }, "connect to WA");

            var init = helloMsg.ToByteArray();

            var result = await NextMessage(init).ConfigureAwait(false);

            var handshake = HandshakeMessage.Parser.ParseFrom(result);

            Logger.Trace(new { handshake }, "handshake recv from WA");

            var KeyEnc = noise.ProcessHandShake(handshake, Creds.NoiseKey);

            ClientPayload node;
            var clientFinish = new HandshakeMessage();
            if (Creds.Me == null)
            {
                node = ValidateConnectionUtil.GenerateRegistrationNode(Creds, SocketConfig);
                Logger.Info(new { node }, "not logged in, attempting registration...");
            }
            else
            {
                node = ValidateConnectionUtil.GenerateLoginNode(Creds.Me.ID, SocketConfig);
                Logger.Info(new { }, "logging in");
            }

            var payloadEnc = noise.Encrypt(node.ToByteArray());

            clientFinish.ClientFinish = new HandshakeMessage.Types.ClientFinish()
            {
                Static = KeyEnc.ToByteString(),
                Payload = payloadEnc.ToByteString()
            };

            // FinishInit runs on the writer loop right after the client-finish frame was encoded (still in handshake mode) and
            // before it is sent, so the very first server frame after our finish is already decoded with the transport keys
            var currentNoise = noise;
            await SendRawMessageAsync(clientFinish.ToByteArray(), currentNoise.FinishInit).ConfigureAwait(false);

            StartKeepAliveRequest(conn);
        }

        #endregion

        /**
         * Connects to WA servers and performs:
         * - simple queries (no retry mechanism, wait for connection establishment)
         * - listen to messages and emit events
         * - query phone connection
         *
         * Fire-and-forget compatibility wrapper around <see cref="ConnectAsync"/>; failures are reported through the close event.
         */
        [Obsolete("Use ConnectAsync (or WASocketSupervisor to keep a connection alive). A WASocket is single-use: it cannot be reconnected after it closed.")]
        public void MakeSocket()
        {
            _ = ObserveConnectAsync(ConnectAsync());
        }

        private async Task ObserveConnectAsync(Task connect)
        {
            try
            {
                await connect.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // already routed to End(); nothing else to do
                Logger.Debug(new { ex.Message }, "connect failed");
            }
        }

        /// <summary>
        /// Opens the WebSocket, starts the reader/writer/dispatcher loops and runs the Noise handshake, all bounded by
        /// <see cref="SocketConfig.ConnectTimeoutMs"/>. Completes when the transport handshake finished (login completes later with the
        /// <c>success</c> node). Any failure ends the connection (close event) and is rethrown.
        /// A socket can be connected once; after it closed, create a new one (see <see cref="WASocketSupervisor"/>).
        /// </summary>
        /// <exception cref="InvalidOperationException">The socket is closed or <see cref="ConnectAsync"/> was already called.</exception>
        public Task ConnectAsync()
        {
            if (IsClosed)
            {
                throw new InvalidOperationException("This WASocket is closed and cannot be reconnected. Create a new WASocket per connection, or use WASocketSupervisor to reconnect automatically.");
            }
            if (Interlocked.Exchange(ref connectStarted, 1) == 1)
            {
                throw new InvalidOperationException("ConnectAsync was already called on this WASocket. A WASocket is single-use; use WASocketSupervisor to reconnect.");
            }

            /** ephemeral key pair used to encrypt/decrypt communication. Unique for each connection */
            EphemeralKeyPair = CryptoUtils.GenerateKeyPair();

            /** WA noise protocol wrapper */
            var currentNoise = MakeNoiseHandler();
            noise = currentNoise;

            UniqueTagId = GenerateMdTagPrefix();
            Epoch = 1;

            var conn = new SocketConnection(
                SocketConfig.TransportFactory(),
                decodeFrame: frame => DecodeFrame(currentNoise, frame),
                encodeFrame: bytes => EncodeFrame(currentNoise, bytes),
                dispatch: DispatchAsync,
                onFrame: OnInlineFrame,
                onClosed: OnConnectionClosed,
                logger: Logger);
            keepAlive = CreateKeepAlive(conn);
            connection = conn;
            if (IsClosed)
            {
                // EndAsync ran before the connection was published and could not stop it
                conn.Dispose();
                return Task.FromException(PendingQueries.ClosedError());
            }

            BeforeConnect();
            return ConnectCoreAsync(conn);
        }

        private BinaryNode DecodeFrame(NoiseHandler handler, byte[] frame)
        {
            BinaryNode node;
            try
            {
                node = handler.DecodeFrameToNode(frame);
            }
            catch (Exception ex)
            {
                // the encrypted stream can't be read past this point: the throw ends the connection with this error
                Logger.Error(new { err = ex.Message }, "error in decoding frame");
                throw;
            }
            if (Logger.Level == LogLevel.Trace)
            {
                if (node.attrs.TryGetValue("id", out var id))
                {
                    Logger.Trace(new { msg = id }, "recv frame");
                }
                else
                {
                    Logger.Trace("recv frame");
                }
            }
            return node;
        }

        private byte[] EncodeFrame(NoiseHandler handler, byte[] bytes)
        {
            var toSend = handler.EncodeFrame(bytes);
            if (Logger.Level == LogLevel.Raw)
            {
                Logger.Raw(new { bytes = Convert.ToBase64String(toSend) }, $"send {toSend.Length} bytes");
            }
            return toSend;
        }

        private async Task ConnectCoreAsync(SocketConnection conn)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(SocketConfig.ConnectTimeoutMs), Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, conn.Token);
            try
            {
                var url = new Uri(BuildWebSocketUrl(SocketConfig.WaWebSocketUrl, Creds?.RoutingInfo));
                var headers = new Dictionary<string, string>
                {
                    ["Origin"] = "https://web.whatsapp.com",
                    ["Host"] = "web.whatsapp.com",
                    ["Sec-WebSocket-Extensions"] = "permessage-deflate; client_max_window_bits",
                };

                await conn.ConnectAsync(url, headers, linked.Token).ConfigureAwait(false);
                conn.Start();
                await ValidateConnection().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var boom = ex switch
                {
                    Boom b => b,
                    OperationCanceledException when timeoutCts.IsCancellationRequested => new Boom("Connection Timed Out", new BoomData(DisconnectReason.TimedOut)),
                    OperationCanceledException => PendingQueries.ClosedError(),
                    _ => new Boom($"WebSocket Error ({ex.Message})", new BoomData(GetCodeFromWsError(ex))),
                };
                await EndAsync(boom).ConfigureAwait(false);
                throw boom;
            }
        }

        /// <summary>Baileys socket.ts: routing info is appended as <c>?ED=&lt;base64url&gt;</c> for wss URLs.</summary>
        internal static string BuildWebSocketUrl(string url, byte[]? routingInfo)
        {
            if (routingInfo is { Length: > 0 } && url.StartsWith("wss:", StringComparison.OrdinalIgnoreCase))
            {
                var ed = Convert.ToBase64String(routingInfo).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                url += (url.Contains('?') ? "&" : "?") + "ED=" + ed;
            }
            return url;
        }

        internal static int GetCodeFromWsError(Exception ex)
        {
            if (ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return (int)DisconnectReason.ConnectionLost;
            }
            // network level failures (abrupt close, reset, DNS) are a lost connection; anything else is a generic failure
            return ex is WebSocketException or IOException or System.Net.Sockets.SocketException
                ? (int)DisconnectReason.ConnectionLost
                : (int)DisconnectReason.BadSession;
        }

        private void OnConnectionClosed(Exception reason)
        {
            End(reason is Boom boom
                ? boom
                : new Boom($"WebSocket Error ({reason.Message})", new BoomData(GetCodeFromWsError(reason))));
        }

        public void WSDisconnect()
        {
            End(PendingQueries.ClosedError());
        }

        private async Task StopConnectionAsync(SocketConnection conn)
        {
            try
            {
                await conn.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug(new { ex.Message }, "error while stopping connection");
            }
        }

        private void BeforeConnect()
        {
            if (Creds.Me != null)
            {
                // start buffering important events
                // if we're logged in
                EV.Buffer();
                DidStartBuffer = true;
            }
            EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { Connection = WAConnectionState.Connecting, ReceivedPendingNotifications = false, Qr = null });
        }

        private NoiseHandler MakeNoiseHandler()
        {
            return new NoiseHandler(EphemeralKeyPair, Logger, Creds?.RoutingInfo, SocketConfig.NoiseCertificateRoot);
        }

        public void OnUnexpectedError(Exception error, string message)
        {
            Logger.Error(error, $"unexpected error in '{message}'");
        }

        /// <summary>Fire-and-forget funnel for internal close causes (handlers running on the loops must not await the join of those loops).</summary>
        private void End(Exception? error)
        {
            _ = EndAsync(error);
        }

        /// <summary>
        /// Single funnel for every close cause (stream error, keep-alive timeout, transport close, logout, QR exhausted, user call):
        /// port of Baileys <c>end()</c>. Idempotent and safe to call concurrently: exactly one close update is emitted per socket and every
        /// caller gets the same task, which completes after the timers were stopped, pending queries failed, the connection loops joined
        /// and the close update emitted. Never throws. Do not await it from inside an event handler running on the connection loops.
        /// </summary>
        public Task EndAsync(Exception? error = null)
        {
            if (Interlocked.Exchange(ref closedFlag, 1) == 1)
            {
                Logger.Trace(new { trace = error?.StackTrace }, "connection already closed");
                return endCompleted.Task;
            }

            _ = RunEndAsync(error);
            return endCompleted.Task;
        }

        private async Task RunEndAsync(Exception? error)
        {
            try
            {
                Logger.Trace(new { trace = error?.StackTrace }, error != null ? "connection errored" : "connection closed");
                try { keepAliveCts?.Cancel(); } catch (ObjectDisposedException) { }
                try { qrTimerToken?.Cancel(); } catch (ObjectDisposedException) { }
                offlineBatches.Stop();

                var reason = error ?? PendingQueries.ClosedError();
                pendingQueries.FailAll(reason);
                Interlocked.Exchange(ref handshakeWaiter, null)?.TrySetException(reason);

                var conn = connection;
                if (conn != null)
                {
                    await StopConnectionAsync(conn).ConfigureAwait(false);
                }

                try
                {
                    await Task.WhenAll(keepAliveTask, qrTask).WaitAsync(EndJoinTimeout).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Trace($"timers did not stop cleanly: {ex.Message}");
                }

                try
                {
                    // release events that are still buffered so the app sees them before the close
                    EV.Flush();
                }
                catch (Exception ex)
                {
                    Logger.Debug(new { ex.Message }, "error while flushing buffered events on close");
                }

                try
                {
                    EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate()
                    {
                        Connection = WAConnectionState.Close,
                        LastDisconnect = new LastDisconnect()
                        {
                            Date = DateTime.Now,
                            Error = error
                        }
                    });

                    // subscribers run asynchronously: the app has seen the close once this completes (bounded, so a stuck handler cannot hang the end)
                    await EV.WaitForIdleAsync().WaitAsync(EventDrainTimeout).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OnUnexpectedError(ex, "close update");
                }
            }
            catch (Exception ex)
            {
                OnUnexpectedError(ex, "end");
            }
            finally
            {
                endCompleted.TrySetResult();
            }
        }

        public void NewAuth()
        {
            Creds = AuthenticationUtils.InitAuthCreds();
            InitStores();
        }

        private void InitStores()
        {
            Repository = SocketConfig.MakeSignalRepository(new AuthenticationState { Creds = Creds, Keys = Keys }, Logger, PnToLidUSyncAsync);

        }
        public static T ExecuteWithExceptionUnwrap<T>(Func<T> func) where T : class
        {
            try
            {
                return func();
            }
            catch (AggregateException ex)
            {
                throw ex;
            }
        }
        public static void ExecuteWithExceptionUnwrap(Action func)
        {
            try
            {
                func();
            }
            catch (AggregateException ex)
            {
                ex.Flatten();
                throw ex.InnerExceptions[0];
            }
            catch (Exception ex)
            {
                throw new Exception(ex.ToString());
            }
        }

    }
}
