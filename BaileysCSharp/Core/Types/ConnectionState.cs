using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Types
{

    public class ConnectionState
    {
        public WAConnectionState Connection { get; set; }
        public bool? IsNewLogin { get; set; }
        public string? QR { get; set; }
        public bool? IsOnline { get; set; }
        public bool ReceivedPendingNotifications { get; set; }
        /// <summary>While active, WhatsApp prevents outgoing messages and calls (Baileys <c>reachoutTimeLock</c>).</summary>
        public ReachoutTimelockState? ReachoutTimeLock { get; set; }

        public LastDisconnect LastDisconnect { get; set; }
    }
}
