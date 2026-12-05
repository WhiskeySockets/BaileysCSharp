using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.ConnectionUpdate, ...) or socket.Ev.Process")]
    public class ConnectionEventStore : LegacyEventStore
    {
        private readonly ConnectionState current = new();

        internal ConnectionEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<ConnectionState>? update;

        /// <summary>
        /// Handlers receive a snapshot of the merged connection state (every partial update is applied on top of the previous ones), except
        /// <c>QR</c>, which is only set on the update that carried it.
        /// </summary>
        public event EventHandler<ConnectionState> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.ConnectionUpdate;
            if (item == null) return;

            item.ApplyTo(current);
            var snapshot = new ConnectionState
            {
                Connection = current.Connection,
                IsNewLogin = current.IsNewLogin,
                IsOnline = current.IsOnline,
                ReceivedPendingNotifications = current.ReceivedPendingNotifications,
                ReachoutTimeLock = current.ReachoutTimeLock,
                LastDisconnect = current.LastDisconnect,
                QR = item.HasQr ? item.Qr : null,
            };
            if (item.HasQr) current.QR = null;
            Raise(update, snapshot);
        }
    }
}
