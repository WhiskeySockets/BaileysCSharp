using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.SyncProgress, ...) or socket.Ev.Process")]
    public class SyncDataEventStore : LegacyEventStore
    {
        internal SyncDataEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<SyncState>? update;
        public event EventHandler<SyncState> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.Get(BaileysEvents.SyncProgress);
            if (item != null) Raise(update, item);
        }
    }
}
