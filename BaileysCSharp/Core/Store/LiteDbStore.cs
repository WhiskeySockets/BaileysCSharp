using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using Google.Protobuf;
using LiteDB;
using Proto;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Store
{
    /// <summary>
    /// Optional LiteDB cache of chats, contacts, messages and group metadata, fed from the socket's events. The socket does not need it:
    /// wire it up with <see cref="Bind(EventEmitter)"/> and, for retries and group sends, <c>SocketConfig.GetMessage</c> /
    /// <c>CachedGroupMetadata</c> (<see cref="GetMessageAsync"/>, <see cref="GetGroupMetadataAsync"/>) and <c>SocketConfig.StateReader</c>.
    /// One store instance can be bound to successive sockets (for example by a supervisor); it is owned and disposed by the application.
    /// </summary>
    public class LiteDbStore : ISocketStateReader, IDisposable
    {
        public const string DatabaseFileName = "store.db";

        private readonly object locker = new();
        private readonly LiteDatabase database;

        private readonly LiteDbCollection<ChatModel> chats;
        private readonly LiteDbCollection<MessageModel> messages;
        private readonly LiteDbCollection<ContactModel> contacts;
        private readonly LiteDbCollection<GroupMetadataModel> groupMetaData;

        private IDisposable? binding;
        private bool changes = true;
        private System.Threading.Timer? checkPoint;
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

            StartTimer();
        }

        /// <summary>Subscribes the store to the emitter's events. Disposing the result (or binding another emitter) unsubscribes.</summary>
        public IDisposable Bind(EventEmitter ev)
        {
            lock (locker)
            {
                binding?.Dispose();
                EV = ev;

                // one batch subscription: a consolidated flush is applied in Baileys' event order, one callback per flush
                var processing = ev.Process(HandleBatch, new SubscriptionOptions(Name: "LiteDbStore"));

                var current = binding = new Subscription(() =>
                {
                    processing.Dispose();
                    lock (locker) { if (ReferenceEquals(EV, ev)) EV = null; }
                });
                return current;
            }
        }

        private sealed class Subscription(Action detach) : IDisposable
        {
            private Action? detach = detach;
            public void Dispose() => Interlocked.Exchange(ref detach, null)?.Invoke();
        }

        public void Destroy()
        {
            database.Dispose();
        }

        private void HandleBatch(EventBatch batch)
        {
            // the order of a consolidated batch (history, chats, messages, contacts, groups) is the order Baileys applies it in
            if (batch.ConnectionUpdate is { } connection) Connection_Update(connection);
            if (batch.MessagingHistorySet is { } history) MessageHistory_Set(null, new[] { history });
            if (batch.ChatsUpsert is { Count: > 0 } chatUpserts) Chats_Upsert(null, chatUpserts.ToArray());
            if (batch.ChatsUpdate is { Count: > 0 } chatUpdates) Chats_Update(null, chatUpdates.ToArray());
            if (batch.ChatsDelete is { Count: > 0 } chatDeletes) Chats_Delete(null, chatDeletes.Select(id => new ChatModel { ID = id }).ToArray());
            if (batch.MessagesUpsert is { } upserted) Message_Upsert(null, upserted);
            if (batch.MessagesUpdate is { } messageUpdates)
            {
                var full = messageUpdates.Where(x => x.Snapshot != null).Select(x => x.Snapshot!).ToArray();
                if (full.Length > 0) Message_Update(null, full);
            }
            if (batch.MessagesDelete is MessagesDeleteKeys deleted && deleted.Keys.Count > 0)
                Message_Delete(null, deleted.Keys.Select(key => new WebMessageInfo { Key = key }).ToArray());
            if (batch.ContactsUpsert is { Count: > 0 } contactUpserts) Contacts_Upsert(null, contactUpserts.ToArray());
            if (batch.ContactsUpdate is { Count: > 0 } contactUpdates) Contacts_Update(null, contactUpdates.ToArray());
            if (batch.Get(BaileysEvents.GroupsUpsert) is { } groupUpserts) foreach (var group in groupUpserts) Group_Upsert(null, group);
            if (batch.GroupsUpdate is { } groupUpdates) foreach (var group in groupUpdates) Group_Update(null, group);
            if (batch.Get(BaileysEvents.GroupParticipantsUpdate) is { } participant) GroupParticipant_Update(null, participant);
        }

        private void GroupParticipant_Update(object? sender, GroupParticipantUpdateModel e)
        {
            lock (locker)
            {
                var group = groupMetaData.FindByID(e.Jid);
                if (group == null) return;

                var participants = (group.Participants ?? []).ToList();
                var existing = participants.FirstOrDefault(x => x.ID == e.Participant);
                switch (e.Action)
                {
                    case "add":
                        if (existing == null) participants.Add(new GroupParticipantModel { ID = e.Participant });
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
                    default:
                        return;
                }
                group.Participants = participants.ToArray();
                group.Size = (ulong)participants.Count;
                groupMetaData.Upsert([group]);
            }
        }

        private void Group_Upsert(object? sender, GroupMetadataModel e)
        {
            lock (locker)
            {
                groupMetaData.Upsert([e]);
            }
        }

        private void Group_Update(object? sender, GroupMetadataModel e)
        {
            lock (locker)
            {
                // updates carry the full group object (see ProcessMessageUtil), so the stored one is replaced
                groupMetaData.Upsert([e]);
            }
        }

        private void Chats_Delete(object? sender, ChatModel[] e)
        {
            lock (locker)
            {
                changes = true;
                foreach (var deleted in e)
                {
                    var existing = chats.FindByID(deleted.ID);
                    if (existing != null) chats.Delete(existing);
                }
            }
        }

        private void Chats_Update(object? sender, ChatModel[] e)
        {
            lock (locker)
            {
                changes = true;
                foreach (var update in e)
                {
                    var existing = GetChat(update.ID);
                    if (existing != null)
                    {
                        existing.Update(update);
                        chats.Update(existing);
                    }
                }
            }
        }

        private void Chats_Upsert(object? sender, ChatModel[] e)
        {
            lock (locker)
            {
                changes = true;
                chats.Upsert(e);
            }
        }

        private void Receipt_Upsert(object? sender, MessageReceipt[] e)
        {
            List<MessageReceipt> updates = new List<MessageReceipt>();

            lock (locker)
            {
                foreach (var item in e)
                {
                    var msg = GetMessage(item.MessageID);
                    if (msg != null)
                    {
                        msg.Receipts = msg.Receipts ?? new List<MessageReceipt>();

                        var info = msg.ToMessageInfo();

                        var receipt = info.UserReceipt.FirstOrDefault(x => x.UserJid == item.RemoteJid);
                        if (receipt == null)
                        {
                            receipt = new UserReceipt()
                            {
                                UserJid = item.RemoteJid
                            };
                            info.UserReceipt.Add(receipt);
                        }

                        switch (item.Status)
                        {
                            case WebMessageInfo.Types.Status.ServerAck:
                            case WebMessageInfo.Types.Status.DeliveryAck:
                                if (!receipt.HasReceiptTimestamp)
                                {
                                    receipt.ReceiptTimestamp = item.Time;
                                }
                                break;
                            case WebMessageInfo.Types.Status.Read:
                                receipt.ReadTimestamp = item.Time;
                                break;
                            case WebMessageInfo.Types.Status.Played:
                                receipt.PlayedTimestamp = item.Time;
                                break;
                            default:
                                break;
                        }

                        var jid = JidEncode(JidDecode(item.RemoteJid)?.User ?? "", "s.whatsapp.net");

                        if (!msg.Receipts.Any(x => x.RemoteJid == jid && x.Status == item.Status))
                        {
                            var recpt = new MessageReceipt()
                            {
                                MessageID = item.MessageID,
                                RemoteJid = jid,
                                Status = item.Status,
                                Time = item.Time,
                            };
                            updates.Add(recpt);
                            msg.Receipts.Add(recpt);
                        }

                        msg.Message = info.ToByteArray();

                        messages.Update(msg);
                    }
                }
            }

            if (updates.Count > 0)
                EV?.Emit(EmitType.Update, updates.ToArray());
        }

        private void Message_Delete(object? sender, WebMessageInfo[] e)
        {
            lock (locker)
            {
                foreach (var item in e)
                {
                    var existing = item.Key?.Id == null ? null : messages.FindByID(item.Key.Id);
                    if (existing != null) messages.Delete(existing);
                }
            }
        }

        private void Message_Update(object? sender, WebMessageInfo[] e)
        {
            lock (locker)
            {
                foreach (var item in e)
                {
                    var msg = GetMessage(item.Key.Id);
                    if (msg != null)
                    {
                        msg.Message = item.ToByteArray();
                        messages.Update(msg);
                    }
                }
            }
        }

        private void Message_Upsert(object? sender, MessageEventModel e)
        {
            var emits = new List<Action>();
            lock (locker)
            {
                var item = e;
                switch (item.Type)
                {
                    case MessageEventType.Append:
                    case MessageEventType.Notify:
                        foreach (var msg in item.Messages)
                        {
                            var jid = JidUtils.JidNormalizedUser(msg.Key.RemoteJid);
                            messages.Upsert([new MessageModel(msg)]);

                            var chat = GetChat(jid);
                            if (chat != null)
                            {
                                chat.UnreadCount++;
                                chat.ConversationTimestamp = msg.MessageTimestamp;
                                emits.Add(() => EV?.Emit(EmitType.Update, chat));
                            }
                            else
                            {
                                var created = new ChatModel()
                                {
                                    ID = jid,
                                    ConversationTimestamp = msg.MessageTimestamp,
                                    UnreadCount = 1
                                };
                                emits.Add(() => EV?.Emit(EmitType.Upsert, created));
                            }

                        }
                        break;
                    default:
                        break;
                }
            }
            // emitted outside the lock: handlers (including this store's own) take it again
            foreach (var emit in emits) emit();
        }

        private void Contacts_Upsert(object? sender, ContactModel[] e)
        {
            lock (locker)
            {
                ContactsUpsert(e.ToList(), replaceExisting: true);
            }
        }

        private void Contacts_Update(object? sender, ContactModel[] e)
        {
            if (e == null || e.Length == 0)
                return;
            lock (locker)
            {
                changes = true;
                var ContactsWithName = e.Where(x => !(string.IsNullOrEmpty(x.Name) || string.IsNullOrWhiteSpace(x.Name))).ToList();
                List<ContactModel> toAdd = new List<ContactModel>();
                foreach (var item in ContactsWithName)
                {
                    if (!toAdd.Any(x => x.ID == item.ID))
                    {
                        toAdd.Add(item);
                    }

                }
                contacts.InsertBulk(toAdd);
            }

        }

        private void Connection_Update(ConnectionUpdate e)
        {
            e.ApplyTo(State);
        }

        private void MessageHistory_Set(object? sender, MessageHistoryModel[] e)
        {
            foreach (var item in e)
            {
                lock (locker)
                {
                    changes = true;
                    if (item.IsLatest)
                    {
                        chats.DeleteAll();
                        messages.DeleteAll();
                    }
                    var chatsAdded = chats.InsertIfAbsent(item.Chats);
                    Logger.Debug(new { chatsAdded = chatsAdded.Select(x => x.ID) }, "synced chats");

                    var oldContacts = ContactsUpsert(item.Contacts, replaceExisting: false);
                    if (item.IsLatest)
                    {
                        foreach (var contact in oldContacts)
                        {
                            var deleted = contacts.Delete(contact);
                        }
                    }

                    Logger.Debug(new { deletedContacts = item.IsLatest ? oldContacts.Length : 0, Contacts = item.Contacts.Select(x => new { x.ID, x.Name }) }, "synced contacts");

                    var newMessages = new List<MessageModel>();
                    foreach (var msg in item.Messages)
                    {
                        newMessages.Add(new MessageModel(msg));
                    }
                    messages.InsertIfAbsent(newMessages);

                    Logger.Debug(new { messages = item.Messages.Count }, "synced messages");
                }
            }
        }

        private ContactModel[] ContactsUpsert(List<ContactModel> newContacts, bool replaceExisting)
        {
            var oldContacts = newContacts.ToList();
            List<ContactModel> toAdd = new List<ContactModel>();
            foreach (var item in newContacts)
            {
                if (!toAdd.Any(x => x.ID == item.ID))
                {
                    toAdd.Add(item);
                }
                oldContacts.Remove(item);
            }
            if (replaceExisting)
                contacts.Upsert(toAdd);
            else
                contacts.InsertBulk(toAdd);
            return oldContacts.ToArray();
        }

        private void OnCheckpoint(object? state)
        {
            lock (locker)
            {
                if (changes && !disposed)
                {
                    try
                    {
                        database.Checkpoint();
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(new { ex.Message }, "store checkpoint failed");
                    }
                }
                changes = false;
            }
        }

        // ---- reads -------------------------------------------------------------------------------------------------------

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
                return messages.FindByID(key);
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
                return groupMetaData.FindByID(jid);
            }
        }

        public ContactModel? GetContact(string jid)
        {
            lock (locker)
            {
                return contacts.FindByID(jid);
            }
        }

        public ChatModel? GetChat(string? jid)
        {
            lock (locker)
            {
                return jid == null ? null : chats.FindByID(jid);
            }
        }

        public List<ContactModel> GetAllContact()
        {
            lock (locker)
            {
                return contacts.Where(x => x.IsUser).ToList();
            }
        }

        public void StartTimer()
        {
            checkPoint?.Dispose();
            checkPoint = new System.Threading.Timer(OnCheckpoint, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        public void DisposeDb()
        {
            lock (locker)
            {
                if (disposed) return;
                binding?.Dispose();
                changes = true;
                OnCheckpoint(null);
                disposed = true;
                checkPoint?.Dispose();
                database.Dispose();
            }
        }

        public void Dispose()
        {
            DisposeDb();
        }
    }
}
