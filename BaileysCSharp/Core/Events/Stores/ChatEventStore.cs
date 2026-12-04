using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.ChatsUpsert/ChatsUpdate/ChatsDelete, ...) or socket.Ev.Process")]
    public class ChatEventStore : LegacyEventStore
    {
        internal ChatEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<ChatModel[]>? upsert;
        private EventHandler<ChatModel[]>? update;
        private EventHandler<ChatModel[]>? delete;
        public event EventHandler<ChatModel[]> Upsert { add { upsert += value; EnsureSubscribed(); } remove { upsert -= value; } }
        public event EventHandler<ChatModel[]> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }
        public event EventHandler<ChatModel[]> Delete { add { delete += value; EnsureSubscribed(); } remove { delete -= value; } }

        protected override void Handle(EventBatch batch)
        {
            if (batch.ChatsUpsert is { Count: > 0 } upserts) Raise(upsert, upserts.ToArray());
            if (batch.ChatsUpdate is { Count: > 0 } updates) Raise(update, updates.ToArray());
            if (batch.ChatsDelete is { Count: > 0 } deletes) Raise(delete, deletes.Select(id => new ChatModel { ID = id }).ToArray());
        }
    }
}
