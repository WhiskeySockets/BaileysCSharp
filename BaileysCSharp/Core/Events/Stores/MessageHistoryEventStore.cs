using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.MessagingHistorySet, ...) or socket.Ev.Process")]
    public class MessageHistoryEventStore : LegacyEventStore
    {
        internal MessageHistoryEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<MessageHistoryModel[]>? set;
        public event EventHandler<MessageHistoryModel[]> Set { add { set += value; EnsureSubscribed(); } remove { set -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.MessagingHistorySet;
            if (item != null) Raise(set, new[] { item });
        }
    }
}
