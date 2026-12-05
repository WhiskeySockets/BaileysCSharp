using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Store
{
    /// <summary>
    /// Optional LiteDB cache of chats, contacts, messages and group metadata. It is a pure consumer of the socket's events (Baileys v7: the
    /// application persists from <c>ev.process</c>): <see cref="Bind(EventEmitter)"/> subscribes one batch handler that applies every
    /// consolidated batch inside a single LiteDB transaction, and the store never emits events back into the socket. Nothing is loaded into
    /// memory up front: reads query LiteDB by id or index. Wire it up with <see cref="Bind(EventEmitter)"/> and, for retries and group sends,
    /// <c>SocketConfig.GetMessage</c> / <c>CachedGroupMetadata</c> (<see cref="GetMessageAsync"/>, <see cref="GetGroupMetadataAsync"/>) and
    /// <c>SocketConfig.StateReader</c>. One store instance can be bound to successive sockets (for example by a supervisor); it is owned and
    /// disposed by the application.
    /// <para>
    /// Unread counts follow Baileys' own in-memory store: <c>chats.upsert</c> / history carry absolute counts; in <c>chats.update</c> a positive
    /// <c>UnreadCount</c> is a delta added to the stored count (what <c>processMessage</c> emits: +1 per unread message, Baileys
    /// <c>process-message.ts</c> line 318, merged by <c>concatChats</c> in the event buffer), a zero or negative one ("read" / "marked unread") is assigned and
    /// zero (read) is assigned, and null means "not part of this update" (<c>ChatModel.UnreadCount</c> is <c>long?</c>).
    /// </para>
    /// </summary>
    public class LiteDbStore : ISocketStateReader, IDisposable, IAsyncDisposable
    {
        public const string DatabaseFileName = "store.db";

        /// <summary>A checkpoint (journal flushed into the data file) is taken after this many written documents.</summary>
        private const int CheckpointEveryWrites = 1000;

        private readonly object locker = new();
        private readonly LiteDatabase database;

        private readonly LiteDbCollection<ChatModel> chats;
        private readonly LiteDbCollection<MessageModel> messages;
        private readonly LiteDbCollection<ContactModel> contacts;
        private readonly LiteDbCollection<GroupMetadataModel> groupMetaData;

        private IDisposable? binding;
        private int writesSinceCheckpoint;
        private bool disposed;

        public ConnectionState State { get; set; }
        public EventEmitter? EV { get; private set; }
        public ILogger Logger { get; }

        /// <param name="folder">Folder that holds <c>store.db</c>; created when missing.</param>
        public LiteDbStore(string folder, ILogger? logger = null)
        {
            State = new ConnectionState();
            Logger = logger ?? new DefaultLogger();
            Directory.CreateDirectory(folder);
            database = new LiteDatabase(new ConnectionString { Filename = Path.Combine(folder, DatabaseFileName) });

            chats = new LiteDbCollection<ChatModel>(database);
            contacts = new LiteDbCollection<ContactModel>(database);
            messages = new LiteDbCollection<MessageModel>(database);
            groupMetaData = new LiteDbCollection<GroupMetadataModel>(database);

            chats.EnsureIndex(x => x.ConversationTimestamp);
            messages.EnsureIndex(x => x.RemoteJid);
            messages.EnsureIndex(x => x.MessageDate);
        }

        /// <summary>Subscribes the store to the emitter's events. Disposing the result (or binding another emitter) unsubscribes.</summary>
        public IDisposable Bind(EventEmitter ev)
        {
            ArgumentNullException.ThrowIfNull(ev);
            lock (locker)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                binding?.Dispose();
                EV = ev;

                // one batch subscription: a consolidated flush is applied in Baileys' event order, one transaction per flush.
                // A failing batch is rolled back and the error is logged by the emitter; later batches are still applied.
                var processing = ev.Process(ApplyBatch, new SubscriptionOptions(Name: "LiteDbStore"));

                var current = binding = new Subscription(() =>
                {
                    processing.Dispose();
                    lock (locker) { if (ReferenceEquals(EV, ev)) EV = null; }
                });
                return current;
            }
        }

        /// <summary>Subscribes the store to a socket's events (same as <c>Bind(socket.EV)</c>). Disposing the result unsubscribes.</summary>
        public IDisposable Bind(WASocket socket)
        {
            ArgumentNullException.ThrowIfNull(socket);
            return Bind(socket.EV);
        }

        private sealed class Subscription(Action detach) : IDisposable
        {
            private Action? detach = detach;
            public void Dispose() => Interlocked.Exchange(ref detach, null)?.Invoke();
        }

        /// <summary>Closes the database (same as <see cref="Dispose"/>); kept for compatibility.</summary>
        public void Destroy()
        {
            DisposeDb();
        }

        /// <summary>
        /// Applies one batch atomically: every change of the batch or none (the transaction is rolled back and the exception rethrown).
        /// The order of a consolidated batch (history, chats, messages, contacts, groups) is the order Baileys applies it in.
        /// </summary>
        internal void ApplyBatch(EventBatch batch)
        {
            lock (locker)
            {
                if (disposed)
                    return;

                var writes = 0;
                database.BeginTrans();
                try
                {
                    if (batch.ConnectionUpdate is { } connection) connection.ApplyTo(State);
                    if (batch.MessagingHistorySet is { } history) writes += MessageHistorySet(history);
                    if (batch.ChatsUpsert is { Count: > 0 } chatUpserts) writes += ChatsUpsert(chatUpserts);
                    if (batch.ChatsUpdate is { Count: > 0 } chatUpdates) writes += ChatsUpdate(chatUpdates);
                    if (batch.ChatsDelete is { Count: > 0 } chatDeletes) writes += ChatsDelete(chatDeletes);
                    if (batch.MessagesUpsert is { } upserted) writes += MessagesUpsert(upserted);
                    if (batch.MessagesUpdate is { Count: > 0 } messageUpdates) writes += MessagesUpdate(messageUpdates);
                    if (batch.MessagesDelete is { } deleted) writes += MessagesDelete(deleted);
                    if (batch.ContactsUpsert is { Count: > 0 } contactUpserts) writes += ContactsUpsert(contactUpserts);
                    if (batch.ContactsUpdate is { Count: > 0 } contactUpdates) writes += ContactsUpdate(contactUpdates);
                    if (batch.Get(BaileysEvents.GroupsUpsert) is { } groupUpserts) writes += GroupsUpsert(groupUpserts);
                    if (batch.GroupsUpdate is { } groupUpdates) writes += GroupsUpsert(groupUpdates);
                    if (batch.Get(BaileysEvents.GroupParticipantsUpdate) is { } participant) writes += GroupParticipantUpdate(participant);

                    database.Commit();
                }
                catch
                {
                    try { database.Rollback(); } catch (Exception ex) { Logger.Debug(new { ex.Message }, "store rollback failed"); }
                    throw;
                }

                CountWrites(writes);
            }
        }

        private void CountWrites(int writes)
        {
            writesSinceCheckpoint += writes;
            if (writesSinceCheckpoint < CheckpointEveryWrites)
                return;

            writesSinceCheckpoint = 0;
            try
            {
                database.Checkpoint();
            }
            catch (Exception ex)
            {
                Logger.Debug(new { ex.Message }, "store checkpoint failed");
            }
        }

        // ---- chats ---------------------------------------------------------------------------------------------------------

        private int ChatsUpsert(IReadOnlyList<ChatModel> upserts)
        {
            // an upsert is absolute (history / absorbed updates already summed by the event buffer): it replaces the stored chat
            chats.Upsert(upserts);
            return upserts.Count;
        }

        private int ChatsUpdate(IReadOnlyList<ChatModel> updates)
        {
            foreach (var update in updates)
            {
                var existing = chats.FindByID(update.ID);
                if (existing == null)
                {
                    // an update for a chat we have never seen (for example the first message of a new chat) creates it
                    existing = ModelMerge.Copy(update);
                    existing.ID = update.ID;
                    chats.Upsert([existing]);
                    continue;
                }

                ApplyChatUpdate(existing, update);
                chats.Update(existing);
            }
            return updates.Count;
        }

        /// <summary>Baileys in-memory store <c>chats.update</c> semantics for the unread counter (positive = delta, 0 / negative = assigned, null = untouched); other members overlay.</summary>
        internal static void ApplyChatUpdate(ChatModel existing, ChatModel update)
        {
            var unread = existing.UnreadCount;
            if (update.UnreadCount is { } u)
                unread = u > 0 ? Math.Max(existing.UnreadCount ?? 0, 0) + u : u;

            ModelMerge.Overlay(existing, update);
            existing.UnreadCount = unread;
        }

        private int ChatsDelete(IReadOnlyList<string> ids)
        {
            foreach (var id in ids)
                chats.Delete(id);
            return ids.Count;
        }

        // ---- messages ------------------------------------------------------------------------------------------------------

        private int MessagesUpsert(MessageEventModel e)
        {
            if (e.Type != MessageEventType.Append && e.Type != MessageEventType.Notify)
                return 0;

            messages.Upsert(e.Messages.Select(m => new MessageModel(m)));
            return e.Messages.Length;
        }

        private int MessagesUpdate(IReadOnlyList<MessageUpdate> updates)
        {
            var count = 0;
            foreach (var item in updates)
            {
                var id = item.Key?.Id;
                var stored = id == null ? null : messages.FindByID(id);
                if (stored == null)
                    continue;

                WebMessageInfo info;
                if (item.Snapshot != null)
                {
                    info = item.Snapshot;
                }
                else if (item.Update != null)
                {
                    info = stored.ToMessageInfo();
                    var u = item.Update;
                    if (u.Message != null) info.Message = u.Message;
                    if (u.MessageStubType.HasValue) info.MessageStubType = u.MessageStubType.Value;
                    if (u.Status.HasValue) info.Status = u.Status.Value;
                    if (u.Starred.HasValue) info.Starred = u.Starred.Value;
                }
                else
                {
                    continue;
                }

                stored.Message = info.ToByteArray();
                messages.Update(stored);
                count++;
            }
            return count;
        }

        private int MessagesDelete(MessagesDelete e)
        {
            switch (e)
            {
                case MessagesDeleteKeys keys:
                    foreach (var key in keys.Keys)
                    {
                        if (key?.Id != null) messages.Delete(key.Id);
                    }
                    return keys.Keys.Count;
                case MessagesDeleteAll all:
                    return messages.DeleteMany(x => x.RemoteJid == all.Jid);
                default:
                    return 0;
            }
        }

        // ---- contacts ------------------------------------------------------------------------------------------------------

        private int ContactsUpsert(IReadOnlyList<ContactModel> items)
        {
            contacts.Upsert(items.GroupBy(x => x.ID).Select(g => g.Last()));
            return items.Count;
        }

        private int ContactsUpdate(IReadOnlyList<ContactModel> items)
        {
            var count = 0;
            foreach (var item in items)
            {
                var existing = contacts.FindByID(item.ID);
                if (existing != null)
                {
                    ModelMerge.Overlay(existing, item);
                    contacts.Update(existing);
                    count++;
                }
                else if (!string.IsNullOrWhiteSpace(item.Name))
                {
                    // unknown contact with a name: keep it (a nameless update of an unknown contact carries nothing worth storing)
                    contacts.Upsert([item]);
                    count++;
                }
            }
            return count;
        }

        // ---- groups --------------------------------------------------------------------------------------------------------

        private int GroupsUpsert(IReadOnlyList<GroupMetadataModel> items)
        {
            // updates carry the full group object (see ProcessMessageUtil), so the stored one is replaced
            groupMetaData.Upsert(items);
            return items.Count;
        }

        private int GroupParticipantUpdate(GroupParticipantUpdateModel e)
        {
            var group = groupMetaData.FindByID(e.Jid);
            if (group == null) return 0;
            if (e.Action is not ("add" or "remove" or "promote" or "demote")) return 0;

            // the affected members; producers that only know the author (older events) fall back to it
            var targets = e.Participants.Count > 0 ? e.Participants : [new GroupParticipantModel { ID = e.Participant }];

            var participants = (group.Participants ?? []).ToList();
            foreach (var target in targets)
            {
                var existing = participants.FirstOrDefault(x => x.ID == target.ID);
                switch (e.Action)
                {
                    case "add":
                        if (existing == null) participants.Add(new GroupParticipantModel { ID = target.ID, PhoneNumber = target.PhoneNumber, Lid = target.Lid, Username = target.Username, ParticipantType = target.ParticipantType });
                        break;
                    case "remove":
                        if (existing != null) participants.Remove(existing);
                        break;
                    case "promote":
                        if (existing != null) existing.ParticipantType = "admin";
                        break;
                    case "demote":
                        if (existing != null) existing.ParticipantType = null;
                        break;
                }
            }
            group.Participants = participants.ToArray();
            group.Size = (ulong)participants.Count;
            groupMetaData.Upsert([group]);
            return 1;
        }

        // ---- history -------------------------------------------------------------------------------------------------------

        private int MessageHistorySet(MessageHistoryModel item)
        {
            if (item.IsLatest)
            {
                chats.DeleteAll();
                messages.DeleteAll();
            }

            var chatsAdded = chats.InsertIfAbsent(item.Chats);
            Logger.Debug(new { chatsAdded = chatsAdded.Select(x => x.ID) }, "synced chats");

            var contactsAdded = contacts.InsertIfAbsent(item.Contacts);
            var messagesAdded = messages.InsertIfAbsent(item.Messages.Select(m => new MessageModel(m)));
            Logger.Debug(new { chats = chatsAdded.Length, contacts = contactsAdded.Length, messages = messagesAdded.Length }, "synced history");

            return chatsAdded.Length + contactsAdded.Length + messagesAdded.Length;
        }

        // ---- reads (all query LiteDB; nothing is held in memory) ---------------------------------------------------------------

        /// <summary>For <c>SocketConfig.GetMessage</c>: the stored message with this key's id, or null.</summary>
        public Task<Message?> GetMessageAsync(MessageKey key, CancellationToken ct = default)
        {
            return Task.FromResult(GetMessage(key));
        }

        /// <summary>For <c>SocketConfig.CachedGroupMetadata</c>: the stored metadata of a group, or null.</summary>
        public Task<GroupMetadataModel?> GetGroupMetadataAsync(string jid, CancellationToken ct = default)
        {
            return Task.FromResult(GetGroup(jid));
        }

        public Message? GetMessage(MessageKey key)
        {
            if (key?.Id == null)
            {
                return null;
            }
            var raw = GetMessage(key.Id);
            if (raw == null)
            {
                return null;
            }
            var web = WebMessageInfo.Parser.ParseFrom(raw.Message);
            return web.Message;
        }

        public MessageModel? GetMessage(string key)
        {
            lock (locker)
            {
                return disposed ? null : messages.FindByID(key);
            }
        }

        /// <summary>A page of the messages of one chat, newest first (uses the <c>RemoteJid</c> index).</summary>
        public List<MessageModel> GetMessages(string remoteJid, int skip = 0, int take = 50)
        {
            lock (locker)
            {
                return messages.Page(x => x.RemoteJid == remoteJid, x => x.MessageDate, descending: true, skip, take);
            }
        }

        public long CountMessages(string remoteJid)
        {
            lock (locker)
            {
                return messages.Count(x => x.RemoteJid == remoteJid);
            }
        }

        /// <summary>A page of chats, most recently active first (uses the <c>ConversationTimestamp</c> index).</summary>
        public List<ChatModel> GetChats(int skip = 0, int take = 50)
        {
            lock (locker)
            {
                return chats.Page<ulong>(null, x => x.ConversationTimestamp, descending: true, skip, take);
            }
        }

        public List<ContactModel> GetAllGroups()
        {
            lock (locker)
            {
                return contacts.Where(x => x.IsGroup).ToList();
            }
        }

        public GroupMetadataModel? GetGroup(string jid)
        {
            lock (locker)
            {
                return disposed ? null : groupMetaData.FindByID(jid);
            }
        }

        public ContactModel? GetContact(string jid)
        {
            lock (locker)
            {
                return disposed ? null : contacts.FindByID(jid);
            }
        }

        public ChatModel? GetChat(string? jid)
        {
            lock (locker)
            {
                return jid == null || disposed ? null : chats.FindByID(jid);
            }
        }

        public List<ContactModel> GetAllContact()
        {
            lock (locker)
            {
                return contacts.Where(x => x.IsUser).ToList();
            }
        }

        /// <summary>Kept for compatibility: checkpoints are now taken after a number of writes, there is no timer.</summary>
        [Obsolete("The store checkpoints after a number of writes; there is no timer to start.")]
        public void StartTimer()
        {
        }

        public void DisposeDb()
        {
            lock (locker)
            {
                if (disposed) return;
                binding?.Dispose();
                disposed = true;
                try
                {
                    database.Checkpoint();
                }
                catch (Exception ex)
                {
                    Logger.Debug(new { ex.Message }, "store checkpoint failed");
                }
                database.Dispose();
            }
        }

        public void Dispose()
        {
            DisposeDb();
        }

        public ValueTask DisposeAsync()
        {
            DisposeDb();
            return ValueTask.CompletedTask;
        }
    }
}
