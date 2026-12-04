using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.MessagesUpsert/MessagesUpdate/MessagesDelete, ...) or socket.Ev.Process")]
    public class MessagingEventStore : LegacyEventStore
    {
        internal MessagingEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<MessageEventModel>? upsert;
        private EventHandler<WebMessageInfo[]>? update;
        private EventHandler<WebMessageInfo[]>? delete;
        public event EventHandler<MessageEventModel> Upsert { add { upsert += value; EnsureSubscribed(); } remove { upsert -= value; } }

        /// <summary>Only updates that carry the full message (<see cref="MessageUpdate.Snapshot"/>) are delivered here.</summary>
        public event EventHandler<WebMessageInfo[]> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        /// <summary>Receives messages that only carry their key.</summary>
        public event EventHandler<WebMessageInfo[]> Delete { add { delete += value; EnsureSubscribed(); } remove { delete -= value; } }

        protected override void Handle(EventBatch batch)
        {
            if (batch.MessagesUpsert is { } upserted) Raise(upsert, upserted);

            if (batch.MessagesUpdate is { } updates)
            {
                var full = updates.Where(x => x.Snapshot != null).Select(x => x.Snapshot!).ToArray();
                if (full.Length > 0) Raise(update, full);
            }

            if (batch.MessagesDelete is MessagesDeleteKeys deleted && deleted.Keys.Count > 0)
                Raise(delete, deleted.Keys.Select(key => new WebMessageInfo { Key = key }).ToArray());
        }
    }
}
