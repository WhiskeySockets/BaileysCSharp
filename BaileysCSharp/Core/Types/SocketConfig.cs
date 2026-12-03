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
        public DefaultLogger Logger { get; set; }
        public bool Mobile => false;//For Now only multi device api
        public AuthenticationState Auth { get; set; }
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
        public SignalRepository MakeSignalRepository(EventEmitter ev)
        {
            return new SignalRepository(Auth, null, Logger);
        }

        internal LiteDbStore MakeStore(EventEmitter ev, DefaultLogger logger)
        {
            return new LiteDbStore(CacheRoot, ev, logger);
        }

        internal Message PatchMessageBeforeSending(Message message, string[] jids)
        {
            return message;
        }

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
