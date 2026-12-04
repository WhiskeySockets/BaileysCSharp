using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using Proto;

namespace BaileysCSharp.Core.Events
{
    /// <summary>
    /// One delivery to <see cref="IEventEmitter.Process"/> handlers (Baileys <c>Partial&lt;BaileysEventMap&gt;</c>): a single event when
    /// emitted unbuffered, or the consolidated set of events when a buffer was flushed. Events keep the order they were added in.
    /// </summary>
    public sealed class EventBatch
    {
        private readonly List<KeyValuePair<BaileysEvent, object>> items = new();

        internal EventBatch()
        {
        }

        public int Count => items.Count;

        public bool Has(BaileysEvent e)
        {
            return IndexOf(e) >= 0;
        }

        /// <summary>The payload of <paramref name="e"/>, or null when this batch does not carry it.</summary>
        public T? Get<T>(BaileysEvent<T> e) where T : class
        {
            var index = IndexOf(e);
            return index < 0 ? null : (T)items[index].Value;
        }

        public bool TryGet<T>(BaileysEvent<T> e, out T value) where T : class
        {
            var found = Get(e);
            value = found!;
            return found != null;
        }

        /// <summary>Every (event name, payload) pair in this batch.</summary>
        public IEnumerable<(string Name, object Payload)> Events => items.Select(x => (x.Key.Name, x.Value));

        internal IEnumerable<KeyValuePair<BaileysEvent, object>> Items => items;

        internal void Set<T>(BaileysEvent<T> e, T payload) where T : class
        {
            var index = IndexOf(e);
            if (index >= 0)
                items[index] = new KeyValuePair<BaileysEvent, object>(e, payload);
            else
                items.Add(new KeyValuePair<BaileysEvent, object>(e, payload));
        }

        internal static EventBatch Single<T>(BaileysEvent<T> e, T payload) where T : class
        {
            var batch = new EventBatch();
            batch.Set(e, payload);
            return batch;
        }

        private int IndexOf(BaileysEvent e)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (ReferenceEquals(items[i].Key, e))
                    return i;
            }
            return -1;
        }

        // Typed accessors for the events most consumers care about.
        public ConnectionUpdate? ConnectionUpdate => Get(BaileysEvents.ConnectionUpdate);
        public CredsUpdate? CredsUpdate => Get(BaileysEvents.CredsUpdate);
        public MessageHistoryModel? MessagingHistorySet => Get(BaileysEvents.MessagingHistorySet);
        public IReadOnlyList<ChatModel>? ChatsUpsert => Get(BaileysEvents.ChatsUpsert);
        public IReadOnlyList<ChatModel>? ChatsUpdate => Get(BaileysEvents.ChatsUpdate);
        public IReadOnlyList<string>? ChatsDelete => Get(BaileysEvents.ChatsDelete);
        public IReadOnlyList<ContactModel>? ContactsUpsert => Get(BaileysEvents.ContactsUpsert);
        public IReadOnlyList<ContactModel>? ContactsUpdate => Get(BaileysEvents.ContactsUpdate);
        public MessageEventModel? MessagesUpsert => Get(BaileysEvents.MessagesUpsert);
        public IReadOnlyList<MessageUpdate>? MessagesUpdate => Get(BaileysEvents.MessagesUpdate);
        public MessagesDelete? MessagesDelete => Get(BaileysEvents.MessagesDelete);
        public IReadOnlyList<MessageReactionModel>? MessagesReaction => Get(BaileysEvents.MessagesReaction);
        public IReadOnlyList<MessageReceiptUpdate>? MessageReceiptUpdate => Get(BaileysEvents.MessageReceiptUpdate);
        public IReadOnlyList<GroupMetadataModel>? GroupsUpdate => Get(BaileysEvents.GroupsUpdate);
    }
}
