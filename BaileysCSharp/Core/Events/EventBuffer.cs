using System.Collections.Concurrent;
using System.Reflection;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using Proto;

namespace BaileysCSharp.Core.Events
{
    /// <summary>
    /// Merge helpers for the C# models. Baileys merges partial JS objects with <c>Object.assign(a, trimUndefined(b))</c>; the C# models cannot express
    /// "unset" for value types, so a member counts as set when it is not null and, for value types, not the default value. Consequently an
    /// explicit reset to a default value (for example <c>Archived = false</c>) inside one buffer window does not override an earlier non-default value.
    /// </summary>
    internal static class ModelMerge
    {
        private sealed class Info
        {
            public PropertyInfo[] Properties = Array.Empty<PropertyInfo>();
            public object?[] Defaults = Array.Empty<object?>();
        }

        private static readonly ConcurrentDictionary<Type, Info> cache = new();

        private static Info GetInfo(Type type)
        {
            return cache.GetOrAdd(type, t =>
            {
                var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.SetMethod != null && p.GetIndexParameters().Length == 0)
                    .ToArray();
                return new Info
                {
                    Properties = props,
                    Defaults = props.Select(p => p.PropertyType.IsValueType ? Activator.CreateInstance(p.PropertyType) : null).ToArray()
                };
            });
        }

        /// <summary>Copies the set members of <paramref name="source"/> onto <paramref name="target"/> (members declared on <typeparamref name="T"/> only).</summary>
        public static void Overlay<T>(T target, T source) where T : class
        {
            var info = GetInfo(typeof(T));
            for (var i = 0; i < info.Properties.Length; i++)
            {
                var value = info.Properties[i].GetValue(source);
                if (value == null)
                    continue;
                var type = info.Properties[i].PropertyType;
                if (type.IsValueType && Equals(value, info.Defaults[i]))
                    continue;
                info.Properties[i].SetValue(target, value);
            }
        }

        public static T Copy<T>(T source) where T : class, new()
        {
            var copy = new T();
            Overlay(copy, source);
            return copy;
        }

        /// <summary>
        /// Baileys <c>concatChats</c> (<c>event-buffer.ts:728</c>): merge <paramref name="b"/> into <paramref name="a"/>. When both carry an unread
        /// count and <paramref name="b"/>'s is &gt;= 0 the counts are summed (a negative "marked unread" of <paramref name="a"/> counts as 0);
        /// otherwise <paramref name="b"/>'s count wins; an unset count of <paramref name="b"/> leaves <paramref name="a"/>'s. Baileys' extra rule
        /// (<c>null</c> neutralises a pending negative counter) is expressed by emitting 0 for such updates (see <c>ChatUtils</c>): 0 replaces a
        /// negative and adds nothing to a positive one. C# cannot tell Baileys' <c>null</c> from <c>undefined</c>, so a literal null is "unset".
        /// </summary>
        public static ChatModel ConcatChats(ChatModel a, ChatModel b)
        {
            var unread = a.UnreadCount;
            if (b.UnreadCount is { } bu)
                unread = a.UnreadCount is { } au && bu >= 0 ? Math.Max(bu, 0) + Math.Max(au, 0) : bu;

            Overlay(a, b);
            a.UnreadCount = unread;
            return a;
        }

        public static string KeyString(MessageKey? key)
        {
            return $"{key?.RemoteJid},{key?.Id},{(key?.FromMe == true ? '1' : '0')}";
        }
    }

    internal sealed class HistorySets
    {
        public OrderedMap<string, ChatModel> Chats = new();
        public OrderedMap<string, ContactModel> Contacts = new();
        public OrderedMap<string, WebMessageInfo> Messages = new();
        public bool Empty = true;
        public bool IsLatest;
        public uint? Progress;
        public HistorySync.Types.HistorySyncType? SyncType;
        public List<PastParticipants>? PastParticipants;
        public uint? ChunkOrder;
        public string? PeerDataRequestSessionId;
    }

    internal sealed class BufferedUpsert
    {
        public MessageEventType Type;
        public WebMessageInfo Message = null!;
    }

    internal sealed class ReactionBucket
    {
        public MessageKey Key = null!;
        public List<MessageReactionModel> Reactions = new();
    }

    internal sealed class ReceiptBucket
    {
        public MessageKey Key = null!;
        public List<MessageReceiptUpdate> Receipts = new();
    }

    /// <summary>Port of Baileys <c>BufferedEventData</c> with <c>append</c> and <c>consolidateEvents</c> (<c>Utils/event-buffer.ts</c>). Not thread safe: the emitter serialises access.</summary>
    internal sealed class BufferedEventData : IBufferedEventView
    {
        public HistorySets History = new();
        public OrderedMap<string, ChatModel> ChatUpserts = new();
        public OrderedMap<string, ChatModel> ChatUpdates = new();
        public OrderedMap<string, bool> ChatDeletes = new();
        public OrderedMap<string, ContactModel> ContactUpserts = new();
        public OrderedMap<string, ContactModel> ContactUpdates = new();
        public OrderedMap<string, BufferedUpsert> MessageUpserts = new();
        public OrderedMap<string, MessageUpdate> MessageUpdates = new();
        public OrderedMap<string, MessageKey> MessageDeletes = new();
        public OrderedMap<string, ReactionBucket> MessageReactions = new();
        public OrderedMap<string, ReceiptBucket> MessageReceipts = new();
        public OrderedMap<string, GroupMetadataModel> GroupUpdates = new();

        // IBufferedEventView
        public bool HasMessageUpsert(MessageKey key) => MessageUpserts.ContainsKey(ModelMerge.KeyString(key));
        public bool HasHistoryMessage(MessageKey key) => History.Messages.ContainsKey(ModelMerge.KeyString(key));
        public bool HasChatUpsert(string chatId) => ChatUpserts.ContainsKey(chatId);
        public bool HasHistoryChat(string chatId) => History.Chats.ContainsKey(chatId);
        public bool HasHistorySet => !History.Empty;

        /// <summary>The conditional chat updates (Baileys: moved into the next buffer on flush so they survive until their condition is decidable).</summary>
        public List<KeyValuePair<string, ChatModel>> TakeConditionalChatUpdates()
        {
            var result = new List<KeyValuePair<string, ChatModel>>();
            foreach (var pair in ChatUpdates.ToList())
            {
                if (pair.Value is ChatUpdate { Conditional: not null })
                {
                    result.Add(pair);
                    ChatUpdates.Remove(pair.Key);
                }
            }
            return result;
        }

        // ---- append ---------------------------------------------------------------------------------------------------------

        public void Append(BaileysEvent e, object payload, HashSet<string> historyCache, ILogger logger)
        {
            if (ReferenceEquals(e, BaileysEvents.MessagingHistorySet))
                AppendHistorySet((MessageHistoryModel)payload, historyCache);
            else if (ReferenceEquals(e, BaileysEvents.ChatsUpsert))
                AppendChatsUpsert((IReadOnlyList<ChatModel>)payload, logger);
            else if (ReferenceEquals(e, BaileysEvents.ChatsUpdate))
                AppendChatsUpdate((IReadOnlyList<ChatModel>)payload);
            else if (ReferenceEquals(e, BaileysEvents.ChatsDelete))
                AppendChatsDelete((IReadOnlyList<string>)payload);
            else if (ReferenceEquals(e, BaileysEvents.ContactsUpsert))
                AppendContactsUpsert((IReadOnlyList<ContactModel>)payload);
            else if (ReferenceEquals(e, BaileysEvents.ContactsUpdate))
                AppendContactsUpdate((IReadOnlyList<ContactModel>)payload);
            else if (ReferenceEquals(e, BaileysEvents.MessagesUpsert))
                AppendMessagesUpsert((MessageEventModel)payload);
            else if (ReferenceEquals(e, BaileysEvents.MessagesUpdate))
                AppendMessagesUpdate((IReadOnlyList<MessageUpdate>)payload);
            else if (ReferenceEquals(e, BaileysEvents.MessagesDelete))
                AppendMessagesDelete((MessagesDelete)payload);
            else if (ReferenceEquals(e, BaileysEvents.MessagesReaction))
                AppendReactions((IReadOnlyList<MessageReactionModel>)payload);
            else if (ReferenceEquals(e, BaileysEvents.MessageReceiptUpdate))
                AppendReceipts((IReadOnlyList<MessageReceiptUpdate>)payload);
            else if (ReferenceEquals(e, BaileysEvents.GroupsUpdate))
                AppendGroupsUpdate((IReadOnlyList<GroupMetadataModel>)payload);
            else
                throw new InvalidOperationException($"\"{e.Name}\" cannot be buffered");
        }

        private void AppendHistorySet(MessageHistoryModel data, HashSet<string> historyCache)
        {
            foreach (var chat in data.Chats ?? new List<ChatModel>())
            {
                var id = chat.ID ?? "";
                // Baileys also copies endOfHistoryTransferType onto an existing chat; the C# model has no such member
                if (!History.Chats.ContainsKey(id) && !historyCache.Contains(id))
                {
                    var stored = ModelMerge.Copy(chat);
                    History.Chats.Set(id, stored);
                    historyCache.Add(id);
                    AbsorbingChatUpdate(stored);
                }
            }

            foreach (var contact in data.Contacts ?? new List<ContactModel>())
            {
                var id = contact.ID ?? "";
                if (History.Contacts.TryGetValue(id, out var existingContact))
                {
                    ModelMerge.Overlay(existingContact, contact);
                }
                else
                {
                    var historyContactId = $"c:{id}";
                    var hasAnyName = !string.IsNullOrEmpty(contact.Notify) || !string.IsNullOrEmpty(contact.Name) || !string.IsNullOrEmpty(contact.VerifiedName);
                    if (!historyCache.Contains(historyContactId) || hasAnyName)
                    {
                        History.Contacts.Set(id, ModelMerge.Copy(contact));
                        historyCache.Add(historyContactId);
                    }
                }
            }

            foreach (var message in data.Messages ?? new List<WebMessageInfo>())
            {
                var key = ModelMerge.KeyString(message.Key);
                if (!History.Messages.ContainsKey(key) && !historyCache.Contains(key))
                {
                    History.Messages.Set(key, message);
                    historyCache.Add(key);
                }
            }

            History.Empty = false;
            // a set without a syncType (an imported group history bundle) must not reset the sync state
            var isSyncChunk = data.SyncType != null;
            if (isSyncChunk)
            {
                History.SyncType = data.SyncType;
            }
            if (data.PastParticipants is { Count: > 0 })
                History.PastParticipants = MergePastParticipants(History.PastParticipants, data.PastParticipants);

            if (isSyncChunk)
            {
                History.Progress = data.Progress;
                History.ChunkOrder = data.ChunkOrder;
                History.PeerDataRequestSessionId = data.PeerDataRequestSessionId;
            }
            History.IsLatest = data.IsLatest || History.IsLatest;
        }

        private static List<PastParticipants> MergePastParticipants(List<PastParticipants>? existing, List<PastParticipants> incoming)
        {
            var merged = new OrderedMap<string, PastParticipants>();
            static string Sig(PastParticipant p) => $"{p.UserJid}:{(p.LeaveTs == 0 ? "" : p.LeaveTs.ToString())}:{(p.LeaveReason == 0 ? "" : ((int)p.LeaveReason).ToString())}";

            void Ingest(PastParticipants entry)
            {
                var key = entry.HasGroupJid ? entry.GroupJid : entry.ToString();
                if (!merged.TryGetValue(key, out var current))
                {
                    var clone = entry.Clone();
                    merged.Set(key, clone);
                    return;
                }

                var seen = current.PastParticipants_.Select(Sig).ToHashSet();
                foreach (var p in entry.PastParticipants_)
                {
                    if (seen.Add(Sig(p)))
                        current.PastParticipants_.Add(p);
                }
            }

            foreach (var entry in existing ?? new List<PastParticipants>()) Ingest(entry);
            foreach (var entry in incoming) Ingest(entry);
            return merged.Values.ToList();
        }

        private void AppendChatsUpsert(IReadOnlyList<ChatModel> chats, ILogger logger)
        {
            foreach (var chat in chats)
            {
                var id = chat.ID ?? "";
                ChatModel? upsert = ChatUpserts.GetOrDefault(id);
                if (id != "" && upsert == null)
                {
                    upsert = History.Chats.GetOrDefault(id);
                    if (upsert != null)
                        logger.Debug(new { chatId = id }, "absorbed chat upsert in chat set");
                }

                if (upsert != null)
                {
                    upsert = ModelMerge.ConcatChats(upsert, chat);
                }
                else
                {
                    upsert = ModelMerge.Copy<ChatModel>(chat);
                    ChatUpserts.Set(id, upsert);
                }

                AbsorbingChatUpdate(upsert);
                ChatDeletes.Remove(id);
            }
        }

        private bool? EvaluateCondition(ChatModel update)
        {
            return update is ChatUpdate { Conditional: not null } cu ? cu.Conditional!(this) : true;
        }

        private void AppendChatsUpdate(IReadOnlyList<ChatModel> updates)
        {
            foreach (var update in updates)
            {
                var chatId = update.ID;
                var matches = EvaluateCondition(update);
                if (matches == true)
                {
                    // if there is an existing upsert, merge the update into it
                    var upsert = History.Chats.GetOrDefault(chatId) ?? ChatUpserts.GetOrDefault(chatId);
                    if (upsert != null)
                    {
                        ModelMerge.ConcatChats(upsert, update);
                    }
                    else
                    {
                        // merge the update into the existing update
                        var chatUpdate = ChatUpdates.GetOrDefault(chatId) ?? new ChatModel { ID = chatId };
                        ChatUpdates.Set(chatId, ModelMerge.ConcatChats(chatUpdate, update));
                    }
                }
                else if (matches == null)
                {
                    // condition yet to be fulfilled
                    ChatUpdates.Set(chatId, update);
                }
                // otherwise: condition not met, the update is invalid

                // if the chat has been updated, ignore any existing chat delete
                ChatDeletes.Remove(chatId);
            }
        }

        private void AppendChatsDelete(IReadOnlyList<string> ids)
        {
            foreach (var chatId in ids)
            {
                if (!ChatDeletes.ContainsKey(chatId))
                    ChatDeletes.Set(chatId, true);

                // remove any prior updates & upserts
                ChatUpdates.Remove(chatId);
                ChatUpserts.Remove(chatId);
                History.Chats.Remove(chatId);
            }
        }

        private void AbsorbingChatUpdate(ChatModel existing)
        {
            var chatId = existing.ID ?? "";
            if (!ChatUpdates.TryGetValue(chatId, out var update))
                return;

            var matches = EvaluateCondition(update);
            if (matches == true)
            {
                if (update is ChatUpdate cu)
                    cu.Conditional = null;
                var merged = ModelMerge.ConcatChats(ModelMerge.Copy<ChatModel>(update), existing);
                ModelMerge.Overlay(existing, merged);
                ChatUpdates.Remove(chatId);
            }
            else if (matches == false)
            {
                ChatUpdates.Remove(chatId);
            }
        }

        private void AppendContactsUpsert(IReadOnlyList<ContactModel> contacts)
        {
            foreach (var contact in contacts)
            {
                var id = contact.ID ?? "";
                var upsert = ContactUpserts.GetOrDefault(id) ?? History.Contacts.GetOrDefault(id);
                if (upsert != null)
                {
                    ModelMerge.Overlay(upsert, contact);
                }
                else
                {
                    upsert = ModelMerge.Copy(contact);
                    ContactUpserts.Set(id, upsert);
                }

                // an upsert absorbs a pending update (the upsert's own members take precedence)
                if (ContactUpdates.TryGetValue(id, out var pending))
                {
                    var merged = ModelMerge.Copy(pending);
                    ModelMerge.Overlay(merged, contact);
                    ModelMerge.Overlay(upsert, merged);
                    ContactUpdates.Remove(id);
                }
            }
        }

        private void AppendContactsUpdate(IReadOnlyList<ContactModel> updates)
        {
            foreach (var update in updates)
            {
                var id = update.ID ?? "";
                // merge into prior upsert
                var upsert = History.Contacts.GetOrDefault(id) ?? ContactUpserts.GetOrDefault(id);
                if (upsert != null)
                {
                    ModelMerge.Overlay(upsert, update);
                }
                else
                {
                    // merge into prior update
                    var contactUpdate = ContactUpdates.GetOrDefault(id);
                    if (contactUpdate == null)
                    {
                        contactUpdate = new ContactModel { ID = id };
                        ContactUpdates.Set(id, contactUpdate);
                    }
                    ModelMerge.Overlay(contactUpdate, update);
                }
            }
        }

        private void AppendMessagesUpsert(MessageEventModel data)
        {
            foreach (var message in data.Messages)
            {
                var key = ModelMerge.KeyString(message.Key);
                var existing = MessageUpserts.GetOrDefault(key)?.Message;
                if (existing == null)
                    existing = History.Messages.GetOrDefault(key);

                if (existing != null)
                    message.MessageTimestamp = existing.MessageTimestamp;

                if (MessageUpdates.TryGetValue(key, out var pendingUpdate))
                {
                    ApplyUpdate(message, pendingUpdate);
                    MessageUpdates.Remove(key);
                }

                if (History.Messages.ContainsKey(key))
                {
                    History.Messages.Set(key, message);
                }
                else
                {
                    var previous = MessageUpserts.GetOrDefault(key);
                    var type = data.Type == MessageEventType.Notify || previous?.Type == MessageEventType.Notify
                        ? MessageEventType.Notify
                        : data.Type;
                    MessageUpserts.Set(key, new BufferedUpsert { Message = message, Type = type });
                }
            }
        }

        private void AppendMessagesUpdate(IReadOnlyList<MessageUpdate> updates)
        {
            foreach (var update in updates)
            {
                var key = update.Key;
                var keyStr = ModelMerge.KeyString(key);
                var existing = History.Messages.GetOrDefault(keyStr) ?? MessageUpserts.GetOrDefault(keyStr)?.Message;
                if (existing != null)
                {
                    ApplyUpdate(existing, update);
                    // if the message was received & read by us the chat counter must have been incremented, so decrement it
                    var status = update.Update?.Status ?? (update.Snapshot is { HasStatus: true } snap ? snap.Status : null);
                    if (status == WebMessageInfo.Types.Status.Read && key?.FromMe != true)
                        DecrementChatReadCounterIfMsgDidUnread(existing);
                }
                else
                {
                    var pending = MessageUpdates.GetOrDefault(keyStr);
                    if (pending == null)
                    {
                        pending = new MessageUpdate { Key = key, Update = new MessageUpdateModel() };
                        MessageUpdates.Set(keyStr, pending);
                    }
                    MergeUpdate(pending, update);
                }
            }
        }

        private static void ApplyUpdate(WebMessageInfo target, MessageUpdate update)
        {
            var u = update.Update;
            if (u != null)
            {
                if (u.Message != null) target.Message = u.Message;
                if (u.MessageTimestamp.HasValue) target.MessageTimestamp = u.MessageTimestamp.Value;
                if (u.MessageStubType.HasValue) target.MessageStubType = u.MessageStubType.Value;
                if (u.Status.HasValue) target.Status = u.Status.Value;
                if (u.Starred.HasValue) target.Starred = u.Starred.Value;
                if (u.PollUpdates != null) foreach (var poll in u.PollUpdates) PollEventUtils.UpdateMessageWithPollUpdate(target, poll);
                if (u.EventResponses != null) foreach (var response in u.EventResponses) PollEventUtils.UpdateMessageWithEventResponse(target, response);
            }

            var s = update.Snapshot;
            if (s != null)
            {
                if (s.Message != null) target.Message = s.Message;
                if (s.HasMessageStubType) target.MessageStubType = s.MessageStubType;
                if (s.HasStatus) target.Status = s.Status;
                if (s.HasStarred) target.Starred = s.Starred;
            }
        }

        private static void MergeUpdate(MessageUpdate target, MessageUpdate source)
        {
            target.Update ??= new MessageUpdateModel();
            var u = source.Update;
            if (u != null)
            {
                if (u.Message != null) target.Update.Message = u.Message;
                if (u.MessageTimestamp.HasValue) target.Update.MessageTimestamp = u.MessageTimestamp;
                if (u.MessageStubType.HasValue) target.Update.MessageStubType = u.MessageStubType;
                if (u.Status.HasValue) target.Update.Status = u.Status;
                if (u.Starred.HasValue) target.Update.Starred = u.Starred;
                if (u.Key != null) target.Update.Key = u.Key;
                if (u.PollUpdates != null) target.Update.PollUpdates = [.. target.Update.PollUpdates ?? [], .. u.PollUpdates];
                if (u.EventResponses != null) target.Update.EventResponses = [.. target.Update.EventResponses ?? [], .. u.EventResponses];
            }
            if (source.Snapshot != null)
                target.Snapshot = source.Snapshot;
        }

        private void DecrementChatReadCounterIfMsgDidUnread(WebMessageInfo message)
        {
            var chatId = message.Key?.RemoteJid ?? "";
            var chat = ChatUpdates.GetOrDefault(chatId) ?? ChatUpserts.GetOrDefault(chatId);
            if (chat != null && IsRealMessage(message) && ShouldIncrementChatUnread(message) && chat.UnreadCount is > 0)
                chat.UnreadCount -= 1;
        }

        private static bool IsRealMessage(WebMessageInfo message)
        {
            var content = MessageUtil.NormalizeMessageContent(message.Message);
            return content != null
                && MessageUtil.GetContentType(content) != null
                && content.ProtocolMessage == null
                && content.ReactionMessage == null
                && content.PollUpdateMessage == null;
        }

        private static bool ShouldIncrementChatUnread(WebMessageInfo message)
        {
            return message.Key?.FromMe != true && message.MessageStubType == WebMessageInfo.Types.StubType.Unknown;
        }

        private void AppendMessagesDelete(MessagesDelete data)
        {
            if (data is MessagesDeleteKeys keys)
            {
                foreach (var key in keys.Keys)
                {
                    var keyStr = ModelMerge.KeyString(key);
                    if (!MessageDeletes.ContainsKey(keyStr))
                        MessageDeletes.Set(keyStr, key);
                    MessageUpserts.Remove(keyStr);
                    MessageUpdates.Remove(keyStr);
                }
            }
            else if (data is MessagesDeleteAll all)
            {
                // Baileys leaves this form as a TODO; here every buffered message of the chat is dropped (the event itself is emitted by the caller)
                foreach (var pair in MessageUpserts.ToList().Where(x => x.Value.Message.Key?.RemoteJid == all.Jid)) MessageUpserts.Remove(pair.Key);
                foreach (var pair in MessageUpdates.ToList().Where(x => x.Value.Key?.RemoteJid == all.Jid)) MessageUpdates.Remove(pair.Key);
                foreach (var pair in History.Messages.ToList().Where(x => x.Value.Key?.RemoteJid == all.Jid)) History.Messages.Remove(pair.Key);
            }
        }

        private void AppendReactions(IReadOnlyList<MessageReactionModel> reactions)
        {
            foreach (var model in reactions)
            {
                var keyStr = ModelMerge.KeyString(model.Key);
                var existing = MessageUpserts.GetOrDefault(keyStr);
                if (existing != null)
                {
                    // the C# reaction model does not carry the reactor's own key, so reactions are appended, not replaced per author
                    existing.Message.Reactions.Add(new Reaction
                    {
                        Key = model.Key,
                        Text = model.ReactionMessage?.Text ?? "",
                        SenderTimestampMs = model.ReactionMessage?.SenderTimestampMs ?? 0,
                    });
                }
                else
                {
                    var bucket = MessageReactions.GetOrDefault(keyStr);
                    if (bucket == null)
                    {
                        bucket = new ReactionBucket { Key = model.Key };
                        MessageReactions.Set(keyStr, bucket);
                    }
                    bucket.Reactions.Add(model);
                }
            }
        }

        private void AppendReceipts(IReadOnlyList<MessageReceiptUpdate> receipts)
        {
            foreach (var item in receipts)
            {
                var keyStr = ModelMerge.KeyString(item.Key);
                var existing = MessageUpserts.GetOrDefault(keyStr);
                if (existing != null)
                {
                    var current = existing.Message.UserReceipt.FirstOrDefault(r => r.UserJid == item.Receipt.UserJid);
                    if (current != null)
                        current.MergeFrom(item.Receipt);
                    else
                        existing.Message.UserReceipt.Add(item.Receipt);
                }
                else
                {
                    var bucket = MessageReceipts.GetOrDefault(keyStr);
                    if (bucket == null)
                    {
                        bucket = new ReceiptBucket { Key = item.Key };
                        MessageReceipts.Set(keyStr, bucket);
                    }

                    var current = bucket.Receipts.FirstOrDefault(r => r.Receipt.UserJid == item.Receipt.UserJid);
                    if (current != null)
                    {
                        current.Receipt.MergeFrom(item.Receipt);
                        if (item.Status.HasValue) current.Status = item.Status;
                    }
                    else
                    {
                        bucket.Receipts.Add(new MessageReceiptUpdate(item.Key, item.Receipt.Clone()) { Status = item.Status });
                    }
                }
            }
        }

        private void AppendGroupsUpdate(IReadOnlyList<GroupMetadataModel> updates)
        {
            // Baileys keeps only the first update per group (its `if (!data.groupUpdates[id])` guard); successive updates are merged here
            foreach (var update in updates)
            {
                var id = update.ID ?? "";
                var existing = GroupUpdates.GetOrDefault(id);
                if (existing == null)
                    GroupUpdates.Set(id, ModelMerge.Copy(update));
                else
                    ModelMerge.Overlay(existing, update);
            }
        }

        // ---- consolidate ----------------------------------------------------------------------------------------------------

        /// <summary>Port of <c>consolidateEvents</c>: one batch with the non-empty events in Baileys' order, or null when nothing was buffered.</summary>
        public EventBatch? Consolidate()
        {
            var batch = new EventBatch();

            if (!History.Empty)
            {
                var set = new MessageHistoryModel(
                    History.Contacts.Values.ToList(),
                    History.Chats.Values.ToList(),
                    History.Messages.Values.ToList(),
                    History.IsLatest)
                {
                    PastParticipants = History.PastParticipants,
                    SyncType = History.SyncType,
                    Progress = History.Progress,
                    ChunkOrder = History.ChunkOrder,
                    PeerDataRequestSessionId = History.PeerDataRequestSessionId,
                };
                batch.Set(BaileysEvents.MessagingHistorySet, set);
            }

            if (ChatUpserts.Count > 0)
                batch.Set(BaileysEvents.ChatsUpsert, (IReadOnlyList<ChatModel>)ChatUpserts.Values.ToList());
            if (ChatUpdates.Count > 0)
                batch.Set(BaileysEvents.ChatsUpdate, (IReadOnlyList<ChatModel>)ChatUpdates.Values.ToList());
            if (ChatDeletes.Count > 0)
                batch.Set(BaileysEvents.ChatsDelete, (IReadOnlyList<string>)ChatDeletes.Keys.ToList());

            if (MessageUpserts.Count > 0)
            {
                var list = MessageUpserts.Values.ToList();
                batch.Set(BaileysEvents.MessagesUpsert, new MessageEventModel(list[0].Type, list.Select(x => x.Message).ToArray()));
            }

            if (MessageUpdates.Count > 0)
                batch.Set(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)MessageUpdates.Values.ToList());
            if (MessageDeletes.Count > 0)
                batch.Set(BaileysEvents.MessagesDelete, (MessagesDelete)new MessagesDeleteKeys(MessageDeletes.Values.ToList()));

            var reactions = MessageReactions.Values.SelectMany(b => b.Reactions).ToList();
            if (reactions.Count > 0)
                batch.Set(BaileysEvents.MessagesReaction, (IReadOnlyList<MessageReactionModel>)reactions);

            var receipts = MessageReceipts.Values.SelectMany(b => b.Receipts).ToList();
            if (receipts.Count > 0)
                batch.Set(BaileysEvents.MessageReceiptUpdate, (IReadOnlyList<MessageReceiptUpdate>)receipts);

            if (ContactUpserts.Count > 0)
                batch.Set(BaileysEvents.ContactsUpsert, (IReadOnlyList<ContactModel>)ContactUpserts.Values.ToList());
            if (ContactUpdates.Count > 0)
                batch.Set(BaileysEvents.ContactsUpdate, (IReadOnlyList<ContactModel>)ContactUpdates.Values.ToList());
            if (GroupUpdates.Count > 0)
                batch.Set(BaileysEvents.GroupsUpdate, (IReadOnlyList<GroupMetadataModel>)GroupUpdates.Values.ToList());

            return batch.Count == 0 ? null : batch;
        }
    }
}
