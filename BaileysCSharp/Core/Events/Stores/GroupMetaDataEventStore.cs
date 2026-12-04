using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.GroupsUpsert/GroupsUpdate, ...) or socket.Ev.Process")]
    public class GroupMetaDataEventStore : LegacyEventStore
    {
        internal GroupMetaDataEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<GroupMetadataModel>? update;
        private EventHandler<GroupMetadataModel>? upsert;
        public event EventHandler<GroupMetadataModel> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }
        public event EventHandler<GroupMetadataModel> Upsert { add { upsert += value; EnsureSubscribed(); } remove { upsert -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var upserts = batch.Get(BaileysEvents.GroupsUpsert);
            if (upserts != null) foreach (var item in upserts) Raise(upsert, item);
            var updates = batch.GroupsUpdate;
            if (updates != null) foreach (var item in updates) Raise(update, item);
        }
    }
}
