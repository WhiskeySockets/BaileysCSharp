using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket.Client;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.Signal.LibSignal;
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
        private SocketConnection? connection;
        private readonly PendingQueries pendingQueries = new();
        private TaskCompletionSource<BinaryNode>? handshakeWaiter;
        private int closedFlag;

        /// <summary>Time of the last inbound frame of the current connection (Baileys <c>lastDateRecv</c>).</summary>
        public DateTime? lastReceived => keepAlive?.LastReceived?.LocalDateTime;
        public KeyPair EphemeralKeyPair { get; set; }

        /// <summary>Difference between the server clock and the local clock in milliseconds, from the <c>t</c> attribute of <c>success</c>/<c>pair-success</c>.</summary>
        public long ServerTimeOffsetMs { get; private set; }

        /// <summary>True while the WebSocket of the current connection is open and not being stopped.</summary>
        public bool IsConnected => connection?.IsOpen ?? false;

        protected Dictionary<string, int> MessageRetries = new Dictionary<string, int>();
        protected Dictionary<string, Func<BinaryNode, Task<bool>>> events = new Dictionary<string, Func<BinaryNode, Task<bool>>>();

        protected SignalRepository Repository { get; set; }
        public LiteDbStore Store { get; set; }

        public string UniqueTagId { get; set; }
        private long epoch;
        public long Epoch
        {
            get => Interlocked.Read(ref epoch);
            set => Interlocked.Exchange(ref epoch, value);
        }
        public bool SendActiveReceipts { get; set; }
        private bool DidStartBuffer { get; set; }

        public DefaultLogger Logger { get; }
        public EventEmitter EV { get; set; }
        public AuthenticationCreds? Creds { get; set; }
        public SocketConfig SocketConfig { get; }
        public SignalKeyStore Keys { get; }

        private TimeProvider Time => SocketConfig.TimeProvider;

        public void Dispose()
        {
            End(new Boom("Connection closed"));
            keepAliveCts?.Cancel();
            connection?.Dispose();

            Store.Destroy();
            Store.DisposeDb();
            Logger.Dispose();
            EV.Dispose();
            Repository.Dispose();
            Store.Dispose();
            Keys.Dispose();
            events.Clear();
            qrTimerToken?.Cancel();
            qrTimerToken?.Dispose();
            keepAliveCts?.Dispose();
            MessageRetries.Clear();
        }

        public void EndConnection(bool destroyStore = false)
        {
            End(new Boom("Connection closed"));

            if (destroyStore)
            {
                Store.Destroy();
                Store.DisposeDb();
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
            EV = new EventEmitter(config.Logger);
            Creds = config.Auth.Creds;
            Keys = config.Auth.Keys;
            Logger = config.Logger;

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
            Logger.Info("offline preview received");
            await SendNodeAsync(new BinaryNode("ib")
            {
                content = new BinaryNode[]
                {
                    new BinaryNode("offline_batch") { attrs = new Dictionary<string, string> { { "count", "100" } } }
                }
            });
            return true;
        }

        private Task<bool> HandleOfflineSyncDone(BinaryNode node)
        {
            var child = GetBinaryNodeChild(node, "offline");
            var offlineNotifs = child?.getattr("count").ToUInt32();
            Logger.Info($"handled {offlineNotifs} offline messages/notifications");

            if (DidStartBuffer)
            {
                EV.Flush();
                Logger.Trace("flushed events for initial buffer");
            }

            EV.Emit(EmitType.Update, new ConnectionState() { ReceivedPendingNotifications = true });

            return Task.FromResult(true);
        }

        #region Keep alive

        private void StartKeepAliveRequest(SocketConnection conn)
        {
            keepAliveCts?.Cancel();
            keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(conn.Token);
            keepAlive?.Start(keepAliveCts.Token);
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

            // query responses complete on the reader (continuations run asynchronously), so a slow handler can never starve them
            pendingQueries.TryComplete(node);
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

        /// <summary>Port of Baileys getErrorCodeFromStreamError.</summary>
        internal static (string reason, int statusCode) GetErrorCodeFromStreamError(BinaryNode node)
        {
            var reasonNode = GetAllBinaryNodeChildren(node).FirstOrDefault();
            var reason = reasonNode?.tag ?? "unknown";

            int statusCode;
            if (node.attrs != null && node.attrs.TryGetValue("code", out var code) && int.TryParse(code, out var parsed) && parsed != 0)
            {
                statusCode = parsed;
            }
            else if (reason == "conflict")
            {
                statusCode = (int)DisconnectReason.ConnectionReplaced;
            }
            else
            {
                statusCode = (int)DisconnectReason.BadSession;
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
            _ = RunQrLoopAsync(refNodes, qrTimerToken.Token);
            return true;
        }

        private async Task RunQrLoopAsync(Queue<BinaryNode> refNodes, CancellationToken token)
        {
            try
            {
                var noiseKeyB64 = Creds.NoiseKey.Public.ToBase64();
                var identityKeyB64 = Creds.SignedIdentityKey.Public.ToBase64();
                var advB64 = Creds.AdvSecretKey;

                var qrTimeout = 60000;
                while (!token.IsCancellationRequested)
                {
                    if (!IsConnected)
                        return;

                    if (refNodes.TryDequeue(out var refNode))
                    {
                        var @ref = Encoding.UTF8.GetString(refNode.ToByteArray());
                        var qr = string.Join(",", @ref, noiseKeyB64, identityKeyB64, advB64);

                        EV.Emit(EmitType.Update, new ConnectionState() { QR = qr });
                    }
                    else
                    {
                        End(new Boom("QR refs attempts ended", new BoomData(DisconnectReason.TimedOut)));
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(qrTimeout), Time, token).ConfigureAwait(false);
                    qrTimeout = 20000;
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

                EV.Emit(EmitType.Update, new ConnectionState() { QR = null, IsNewLogin = true });

                await SendNodeAsync(reply).ConfigureAwait(false);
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
                await UploadPreKeysToServerIfRequired().ConfigureAwait(false);
                await SendPassiveIq("active").ConfigureAwait(false);

                Logger.Info("opened connection to WA");
                EV.Emit(EmitType.Update, new ConnectionState() { Connection = WAConnectionState.Open });
            }
            catch (Exception err)
            {
                Logger.Error(err, "error in opening connection");
                End(err as Boom ?? new Boom(err.Message, new BoomData(DisconnectReason.BadSession)));
            }
            return true;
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

        public Task<BinaryNode> QueryAsync(BinaryNode iq, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (!iq.attrs.TryGetValue("id", out var id))
            {
                iq.attrs["id"] = id = GenerateMessageTag();
            }

            var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(SocketConfig.DefaultQueryTimeoutMs);
            return pendingQueries.QueryAsync(id, () => SendNodeAsync(iq, ct), effectiveTimeout, Time, ct);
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
            var result = await Query(iq);

        }

        private async Task UploadPreKeysToServerIfRequired()
        {
            var preKeyCount = await GetAvailablePreKeysOnServer();
            Logger.Info($"{preKeyCount} pre-keys found on server");
            if (preKeyCount <= Constants.MIN_PREKEY_COUNT)
            {
                await UploadPreKeys();
            }
        }

        protected async Task UploadPreKeys()
        {
            if (Creds == null)
            {
                throw new ArgumentNullException(nameof(Creds));
            }
            var node = ValidateConnectionUtil.GetNextPreKeysNode(Creds, Keys, Constants.INITIAL_PREKEY_COUNT);
            await Query(node);

            EV.Emit(EmitType.Update, Creds);
        }

        private async Task<int> GetAvailablePreKeysOnServer()
        {
            var iq = new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>()
                {
                    {"id", GenerateMessageTag() },
                    {"type","get" },
                    {"xmlns" ,"encrypt" },
                    {"to",Constants.S_WHATSAPP_NET }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode("count")
                }
            };
            var result = await Query(iq);
            var countChild = GetBinaryNodeChild(result, "count");
            return +(Convert.ToInt32(countChild?.attrs["value"]));
        }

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
        /// </summary>
        public Task ConnectAsync()
        {
            var previous = connection;
            if (previous != null)
            {
                _ = ObserveStopAsync(previous);
            }

            /** ephemeral key pair used to encrypt/decrypt communication. Unique for each connection */
            EphemeralKeyPair = CryptoUtils.GenerateKeyPair();

            /** WA noise protocol wrapper */
            var currentNoise = MakeNoiseHandler();
            noise = currentNoise;

            UniqueTagId = GenerateMdTagPrefix();
            Epoch = 1;

            pendingQueries.Open();
            Volatile.Write(ref closedFlag, 0);

            var conn = new SocketConnection(
                SocketConfig.TransportFactory(),
                decodeFrame: frame => DecodeFrame(currentNoise, frame),
                encodeFrame: bytes => EncodeFrame(currentNoise, bytes),
                dispatch: DispatchAsync,
                onFrame: OnInlineFrame,
                onClosed: OnConnectionClosed,
                logger: Logger);
            connection = conn;
            keepAlive = CreateKeepAlive(conn);

            BeforeConnect();
            return ConnectCoreAsync(conn);
        }

        private BinaryNode DecodeFrame(NoiseHandler handler, byte[] frame)
        {
            var node = handler.DecodeFrameToNode(frame);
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
                End(boom);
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

        private async Task ObserveStopAsync(SocketConnection conn)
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
            EV.Emit(EmitType.Upsert, new ConnectionState() { Connection = WAConnectionState.Connecting, ReceivedPendingNotifications = false, QR = null });
        }

        private NoiseHandler MakeNoiseHandler()
        {
            return new NoiseHandler(EphemeralKeyPair, Logger, Creds?.RoutingInfo);
        }

        public void OnUnexpectedError(Exception error, string message)
        {
            Logger.Error(error, $"unexpected error in '{message}'");
        }

        /// <summary>
        /// Single funnel for every close cause: stops keep-alive/QR, fails all pending queries, stops the connection loops
        /// and emits the close update. Idempotent per connection.
        /// </summary>
        private void End(Exception? error)
        {
            if (Interlocked.Exchange(ref closedFlag, 1) == 1)
            {
                Logger.Trace(new { trace = error?.StackTrace }, "connection already closed");
                return;
            }

            Logger.Trace(new { trace = error?.StackTrace }, error != null ? "connection errored" : "connection closed");
            keepAliveCts?.Cancel();
            qrTimerToken?.Cancel();

            var reason = error ?? PendingQueries.ClosedError();
            pendingQueries.FailAll(reason);
            Interlocked.Exchange(ref handshakeWaiter, null)?.TrySetException(reason);

            var conn = connection;
            if (conn != null)
            {
                _ = ObserveStopAsync(conn);
            }

            EV.Emit(EmitType.Update, new ConnectionState()
            {
                Connection = WAConnectionState.Close,
                LastDisconnect = new LastDisconnect()
                {
                    Date = DateTime.Now,
                    Error = error
                }
            });
        }

        public void NewAuth()
        {
            Creds = AuthenticationUtils.InitAuthCreds();
            InitStores();
        }

        private void InitStores()
        {
            Repository = SocketConfig.MakeSignalRepository(EV);
            Store = SocketConfig.MakeStore(EV, Logger);

        }
        public List<ContactModel> GetAllContact()
        {
            return Store.GetAllContact();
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
