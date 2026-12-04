using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.GroupParticipantsUpdate, ...) or socket.Ev.Process")]
    public class GroupParticipantEventStore : LegacyEventStore
    {
        internal GroupParticipantEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<GroupParticipantUpdateModel>? update;
        public event EventHandler<GroupParticipantUpdateModel> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.Get(BaileysEvents.GroupParticipantsUpdate);
            if (item != null) Raise(update, item);
        }
    }
}
