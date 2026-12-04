using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.PresenceUpdate, ...) or socket.Ev.Process")]
    public class PresenceEventStore : LegacyEventStore
    {
        internal PresenceEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<PresenceModel>? update;
        public event EventHandler<PresenceModel> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.Get(BaileysEvents.PresenceUpdate);
            if (item != null) Raise(update, item);
        }
    }
}
