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
using BaileysCSharp.Core.Types.Groups;

namespace BaileysCSharp.Core.Types
{
    public class SocketConfig
    {
        public uint[] Version { get; set; }
        public string? SessionName { get; set; }
        public string[] Browser { get; set; }
        public SocketConfig()
        {
            Browser = Browsers.Ubuntu("Chrome");
            Version = [2,3000,1056491763];// [2, 3000, 1016692204];
            Logger = new DefaultLogger();
            Logger.Level = LogLevel.Trace;
            AppStateMacVerification = new AppStateMacVerification();
            ConnectTimeoutMs = 20000;
            KeepAliveIntervalMs = 30000;
            DefaultQueryTimeoutMs = 60000;
            MarkOnlineOnConnect = true;
            FireInitQueries = true;
        }

        /// <summary>WhatsApp Web socket endpoint (Baileys <c>waWebSocketUrl</c>).</summary>
        public string WaWebSocketUrl { get; set; } = "wss://web.whatsapp.com/ws/chat";
        /// <summary>Clock used by the keep-alive, query timeouts and connect timeouts (replaceable in tests).</summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;
        /// <summary>Transport factory (replaceable in tests).</summary>
        internal Func<Socket.Client.IWebSocketTransport> TransportFactory { get; set; } = () => new Socket.Client.ClientWebSocketTransport();
        public int ConnectTimeoutMs { get; set; }
        public int KeepAliveIntervalMs { get; set; }
        public int DefaultQueryTimeoutMs { get; set; }
        public int QrTimeout { get; set; }
        public bool MarkOnlineOnConnect { get; set; }
        public bool FireInitQueries { get; set; }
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
        public DefaultLogger Logger { get; set; }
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
        public bool SyncFullHistory { get; set; }

        public AppStateMacVerification AppStateMacVerification { get; set; }

        public bool ShouldSyncHistoryMessage()
        {
            return true;
        }

        public bool ShouldIgnoreJid(string jid = "")
        {
            return false;
        }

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

        internal Message PatchMessageBeforeSending(Message message, string[] jids)
        {
            return message;
        }

        /// <summary>
        /// <c>&lt;assembly dir&gt;/&lt;SessionName&gt;</c>, created on first access. Not used by the library any more: the auth folder is whatever the
        /// application passes to <see cref="MultiFileAuthState.OpenAsync"/>, and the LiteDB store location is chosen by the application.
        /// </summary>
        public string CacheRoot
        {
            get
            {
                var path = Path.Combine(Root, SessionName);
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }
                return path;
            }
        }
    }
}
