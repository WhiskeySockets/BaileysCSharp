using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Defaults;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Types.Groups;

namespace BaileysCSharp.Core.Types
{
    /// <summary>Root of the Noise certificate chain (Baileys <c>NoiseCertificateRoot</c>).</summary>
    public sealed class NoiseCertificateRoot
    {
        /// <summary>32-byte Curve25519 public key that signs the intermediate certificate.</summary>
        public required byte[] PublicKey { get; init; }
        /// <summary>Serial of the root, which the intermediate names as its issuer. Defaults to 0.</summary>
        public uint Serial { get; init; }
    }

    public class SocketConfig
    {
        public uint[] Version { get; set; }
        public string? SessionName { get; set; }
        public string[] Browser { get; set; }
        public SocketConfig()
        {
            Browser = Browsers.Ubuntu("Chrome");
            Version = [2,3000,1057620564];// [2, 3000, 1016692204];
            Logger = new DefaultLogger { Level = LogLevel.Trace };
            AppStateMacVerification = new AppStateMacVerification();
            ConnectTimeoutMs = 20000;
            KeepAliveIntervalMs = 30000;
            DefaultQueryTimeoutMs = 60000;
            MarkOnlineOnConnect = true;
            FireInitQueries = true;
        }

        /// <summary>The Baileys default of <c>shouldSyncHistoryMessage</c>: everything except the FULL history sync.</summary>
        public static bool DefaultShouldSyncHistoryMessage(Message.Types.HistorySyncNotification notification)
            => notification.SyncType != Message.Types.HistorySyncType.Full;

        /// <summary>WhatsApp Web socket endpoint (Baileys <c>waWebSocketUrl</c>).</summary>
        public string WaWebSocketUrl { get; set; } = "wss://web.whatsapp.com/ws/chat";
        /// <summary>Clock used by the keep-alive, query timeouts and connect timeouts (replaceable in tests).</summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;
        /// <summary>Transport factory (replaceable in tests).</summary>
        internal Func<Socket.Client.IWebSocketTransport> TransportFactory { get; set; } = () => new Socket.Client.ClientWebSocketTransport();
        public int ConnectTimeoutMs { get; set; }
        public int KeepAliveIntervalMs { get; set; }
        public int DefaultQueryTimeoutMs { get; set; }
        /// <summary>
        /// Time a QR code lives in ms (Baileys <c>qrTimeout</c>). 0 (or less) keeps Baileys' behavior: 60000 for the first QR, 20000 for the following ones.
        /// </summary>
        public int QrTimeout { get; set; }
        /// <summary>Mark the client as online whenever the socket connects (Baileys <c>markOnlineOnConnect</c>, default true).</summary>
        public bool MarkOnlineOnConnect { get; set; }
        /// <summary>Fire the init queries (props, blocklist, privacy, ...) after login (Baileys <c>fireInitQueries</c>, default true).</summary>
        public bool FireInitQueries { get; set; }
        /// <summary>Emit events for actions done by this socket (own sent messages) (Baileys <c>emitOwnEvents</c>, default true).</summary>
        public bool EmitOwnEvents { get; set; } = true;
        /// <summary>Alphanumeric country code (USA = US) of the number used, sent in the user agent (Baileys <c>countryCode</c>, default US).</summary>
        public string CountryCode { get; set; } = "US";
        /// <summary>Retry options of the transactions of the signal key store (Baileys <c>transactionOpts</c>: 10 retries, 3 s apart).</summary>
        public TransactionOptions TransactionOpts { get; set; } = new();
        /// <summary>Retry requests sent / answered per message before giving up (Baileys <c>maxMsgRetryCount</c>).</summary>
        public int MaxMsgRetryCount { get; set; } = 5;
        /// <summary>Delay after each retry request (Baileys <c>retryRequestDelayMs</c>).</summary>
        public int RetryRequestDelayMs { get; set; } = 250;
        /// <summary>Cache recently sent messages so retry receipts can be answered without <see cref="GetMessage"/> (Baileys <c>enableRecentMessageCache</c>).</summary>
        public bool EnableRecentMessageCache { get; set; } = true;
        /// <summary>Recreate the Signal session on repeated retries (Baileys <c>enableAutoSessionRecreation</c>).</summary>
        public bool EnableAutoSessionRecreation { get; set; } = true;

        /// <summary>Hosts tried for media uploads before the ones of the media connection (Baileys <c>customUploadHosts</c>).</summary>
        public string[]? CustomUploadHosts { get; set; }
        /// <summary>Fetch an Open Graph preview for text messages with an https URL that carry no preview (Baileys always passes <c>getUrlInfo</c>).</summary>
        public bool GenerateLinkPreview { get; set; } = true;
        /// <summary>Preview thumbnail width in px (Baileys <c>linkPreviewImageThumbnailWidth</c>).</summary>
        public int LinkPreviewImageThumbnailWidth { get; set; } = 192;
        /// <summary>Upload the preview image as <c>thumbnail-link</c> media (Baileys <c>generateHighQualityLinkPreview</c>).</summary>
        public bool GenerateHighQualityLinkPreview { get; set; }
        /// <summary>Timeout of each link preview fetch in ms (Baileys uses 3000).</summary>
        public int LinkPreviewFetchTimeoutMs { get; set; } = 3000;
        /// <summary>Logger of the socket. Any <see cref="ILogger"/>: <see cref="DefaultLogger"/> (default) or an adapter such as <see cref="MicrosoftLoggerAdapter"/> (see <c>UseMicrosoftLogging</c>).</summary>
        public ILogger Logger { get; set; }
        /// <summary>
        /// Root key the server's Noise certificate chain must lead back to (Baileys <c>noiseCertificateRoot</c>). Null (default) trusts only
        /// WhatsApp's own root. Set it only for a mock or test server.
        /// </summary>
        public NoiseCertificateRoot? NoiseCertificateRoot { get; set; }
        public bool Mobile => false;//For Now only multi device api
        /// <summary>Creds and key store. The socket wraps the key store itself (cache + transactions, like Baileys); it stays owned by the caller.</summary>
        public AuthenticationState Auth { get; set; }

        /// <summary>
        /// Baileys <c>getMessage</c>: returns a message that was sent earlier, used to resend it on retry requests / acks that report
        /// missing devices. The default finds nothing (retries of messages then cannot be answered).
        /// </summary>
        public Func<MessageKey, CancellationToken, Task<Message?>> GetMessage { get; set; } = (_, _) => Task.FromResult<Message?>(null);

        /// <summary>
        /// Baileys <c>cachedGroupMetadata</c>: returns cached group metadata so group sends avoid a metadata query. The default finds nothing
        /// (the metadata is then queried from the server).
        /// </summary>
        public Func<string, CancellationToken, Task<GroupMetadataModel?>> CachedGroupMetadata { get; set; } = (_, _) => Task.FromResult<GroupMetadataModel?>(null);

        /// <summary>Optional reader of application state, see <see cref="ISocketStateReader"/>. Null means none.</summary>
        public ISocketStateReader? StateReader { get; set; }
        /// <summary>Ask the phone for the full history on pairing (Baileys <c>syncFullHistory</c>, default true).</summary>
        public bool SyncFullHistory { get; set; } = true;

        /// <summary>Baileys <c>pushName</c>: the initial push name carried in the registration and login <c>ClientPayload</c> (null: not sent).</summary>
        public string? PushName { get; set; }

        /// <summary>
        /// Baileys <c>autoImportGroupHistory</c>: download group message history bundles sent to this account (when it joins a group) and emit their
        /// messages with <c>messaging-history.set</c>. Off by default; <c>ImportGroupHistoryBundle</c> does the same on demand.
        /// </summary>
        public bool AutoImportGroupHistory { get; set; }

        /// <summary>
        /// Injected cache of the device lists of users (Baileys <c>userDevicesCache</c>). When null the socket creates (and disposes) its own,
        /// 5 minute TTL one; an injected one belongs to the application and is not disposed by the socket.
        /// </summary>
        public UserDevicesCache? UserDevicesCache { get; set; }
        /// <summary>Injected retry counters (Baileys <c>msgRetryCounterCache</c>). Null uses the built-in bounded TTL caches.</summary>
        public IMsgRetryCounterCache? MsgRetryCounterCache { get; set; }
        /// <summary>Injected placeholder resend tracking (Baileys <c>placeholderResendCache</c>). Null creates one per socket.</summary>
        public PlaceholderResendCache? PlaceholderResendCache { get; set; }
        /// <summary>Injected call offer cache (Baileys <c>callOfferCache</c>). Null creates one per socket.</summary>
        public CallOfferCache? CallOfferCache { get; set; }

        public AppStateMacVerification AppStateMacVerification { get; set; }

        /// <summary>
        /// Baileys <c>shouldSyncHistoryMessage</c>: whether a history sync notification is processed. The default syncs everything except
        /// the FULL history type (Baileys default).
        /// </summary>
        public Func<Message.Types.HistorySyncNotification, bool> ShouldSyncHistoryMessage { get; set; } = DefaultShouldSyncHistoryMessage;

        /// <summary>
        /// Baileys <c>shouldIgnoreJid</c>: jids for which no event is emitted and whose messages are not decrypted. The default ignores nothing.
        /// </summary>
        public Func<string, bool> ShouldIgnoreJid { get; set; } = _ => false;

        /// <summary>
        /// Baileys <c>getStatusSessionMode</c>: whether status publications decrypt with a separate <c>_status</c> session. 0 never, 1 (default) when
        /// the stanza's <c>&lt;meta session_scope="status"&gt;</c> says so (status@broadcast always), 2 same as 1, 3 always for statuses.
        /// </summary>
        public Func<int>? GetStatusSessionMode { get; set; }

        private static string Root
        {
            get
            {
                return Path.GetDirectoryName(typeof(BaseSocket).Assembly.Location);
            }
        }
        public SignalRepository MakeSignalRepository(AuthenticationState auth, BaileysCSharp.Core.Logging.ILogger? logger = null,
            Func<IReadOnlyList<string>, Task<IReadOnlyList<BaileysCSharp.Core.Events.LidMapping>?>>? pnToLid = null)
        {
            return new SignalRepository(auth, null, logger ?? Logger, pnToLid, TimeProvider);
        }

        /// <summary>
        /// Baileys <c>patchMessageBeforeSending</c>: last chance to change the message before it is encoded and encrypted; receives the recipient
        /// jids (empty for newsletters). The default returns the message unchanged. (Baileys' per-recipient result list is not supported: one patched
        /// message is used for all recipients.)
        /// </summary>
        public Func<Message, string[], Message> PatchMessageBeforeSending { get; set; } = (message, _) => message;

        private string? cacheRoot;

        /// <summary>
        /// Folder for per-session files. Set an explicit path (relative paths are made absolute) to keep it away from the assembly folder
        /// (read-only installs); when not set it is <c>&lt;assembly dir&gt;/&lt;SessionName&gt;</c>. Created on first access. The library does not
        /// read it itself: the auth folder is what the application passes to <see cref="MultiFileAuthState.OpenAsync"/> and the store location
        /// is chosen by the application.
        /// </summary>
        public string CacheRoot
        {
            get
            {
                var path = cacheRoot ?? Path.Combine(Root, SessionName ?? "session");
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
                return path;
            }
            set => cacheRoot = string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
        }
    }
}
