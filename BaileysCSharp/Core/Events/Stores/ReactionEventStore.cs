using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.MessagesReaction, ...) or socket.Ev.Process")]
    public class ReactionEventStore : LegacyEventStore
    {
        internal ReactionEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<MessageReactionModel>? react;
        public event EventHandler<MessageReactionModel> React { add { react += value; EnsureSubscribed(); } remove { react -= value; } }

        protected override void Handle(EventBatch batch)
        {
            if (batch.MessagesReaction is { } items) foreach (var item in items) Raise(react, item);
        }
    }
}
