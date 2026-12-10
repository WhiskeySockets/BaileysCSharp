using System.Collections.Concurrent;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Events;
using Microsoft.Extensions.Time.Testing;
using Proto;

#pragma warning disable CS0618 // the legacy stores are obsolete; the shim tests use them on purpose

namespace BaileysCSharp.Tests.Events
{
    /// <summary>
    /// EventEmitter (port of Baileys' event buffer): delivery, buffering/flush lifecycle, consolidation rules, handler isolation and the
    /// legacy store adapters. Every test owns its emitter, so they are parallel-safe. Delivery is asynchronous: tests wait with WaitForIdleAsync.
    /// </summary>
    public class EventEmitterTests
    {
        private const string Jid = "27111111111@s.whatsapp.net";

        private static EventEmitter NewEmitter(TimeProvider? time = null) => new(new DefaultLogger { Level = LogLevel.Fatal }, time);

        private static WebMessageInfo Message(string id, string jid = Jid, bool fromMe = false, ulong ts = 1) => new()
        {
            Key = new MessageKey { Id = id, RemoteJid = jid, FromMe = fromMe },
            Message = new Message { Conversation = "hi " + id },
            MessageTimestamp = ts,
        };

        private static MessageKey Key(string id, string jid = Jid, bool fromMe = false) => new() { Id = id, RemoteJid = jid, FromMe = fromMe };
        private static ChatModel Chat(string id, long? unread = null) => new() { ID = id, UnreadCount = unread };
        private static IReadOnlyList<T> L<T>(params T[] items) => items;

        private sealed class Recorder
        {
            public ConcurrentQueue<EventBatch> Batches { get; } = new();
            public IDisposable Subscription { get; }
            public Recorder(EventEmitter ev) => Subscription = ev.Process(b => Batches.Enqueue(b));
            public List<EventBatch> All => Batches.ToList();
            public EventBatch Single() => Batches.Single();
        }

        private static Task<Recorder> Record(EventEmitter ev) => Task.FromResult(new Recorder(ev));

        private static MessageUpdate StatusUpdate(MessageKey key, WebMessageInfo.Types.Status status) =>
            new() { Key = key, Update = new MessageUpdateModel { Status = status } };

        // ---- delivery -------------------------------------------------------------------------------------------------------

        [Test]
        public async Task NonBufferableEvents_AreEmittedImmediately_EvenWhileBuffering()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.CredsUpdate, new CredsUpdate(AuthenticationUtils.InitAuthCreds()));
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Qr = "qr" });
            await ev.WaitForIdleAsync();

            Assert.That(rec.All.Select(b => b.Events.Single().Name), Is.EqualTo(new[] { "creds.update", "connection.update" }));
        }

        [Test]
        public async Task BufferableEvents_AreNotDelayed_WhenNotBuffering()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpsert!.Select(c => c.ID), Is.EqualTo(new[] { "1@g.us" }));
            Assert.That(ev.Flush(), Is.False, "nothing is buffered");
        }

        [Test]
        public async Task Buffer_HoldsBufferableEvents_UntilFlush_AsOneConsolidatedBatch()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));
            ev.Emit(BaileysEvents.ContactsUpsert, L(new ContactModel { ID = "c@s.whatsapp.net", Name = "C" }));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty);
            Assert.That(ev.IsBuffering, Is.True);

            Assert.That(ev.Flush(), Is.True);
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.Events.Select(e => e.Name), Is.EqualTo(new[] { "chats.upsert", "messages.upsert", "contacts.upsert" }), "Baileys consolidation order");
            Assert.That(ev.IsBuffering, Is.False);
            Assert.That(ev.Flush(), Is.False);
        }

        [Test]
        public async Task NestedBuffer_AFlushReleasesEverything_LikeBaileys()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));

            Assert.That(ev.Flush(), Is.True);
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
            Assert.That(ev.Flush(), Is.False);
        }

        [Test]
        public async Task BeginBuffer_NodeScopesDoNotFlushTheLoginBuffer()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer(); // the initial login buffer
            using (ev.BeginBuffer())
            {
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));
            }
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty, "the node scope ended but the login buffer still holds");
            Assert.That(ev.IsBuffering, Is.True);

            ev.Flush();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task BeginBuffer_ParallelScopes_FlushWhenTheLastEnds()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            var a = ev.BeginBuffer();
            var b = ev.BeginBuffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));

            a.Dispose();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty);

            b.Dispose();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
            Assert.That(ev.IsBuffering, Is.False);
        }

        [Test]
        public async Task BeginBuffer_AScopeFromAnEarlierBuffer_DoesNotFlushALaterOne()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            var stale = ev.BeginBuffer();
            ev.Flush(); // explicit flush drops every hold
            ev.Buffer(); // a new buffer, e.g. waiting for the app state key
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1@g.us")));

            stale.Dispose();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty);
            Assert.That(ev.IsBuffering, Is.True);
        }

        // ---- consolidation --------------------------------------------------------------------------------------------------

        [Test]
        public async Task MessageUpsertThenUpdate_IsMergedIntoTheUpsert()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("A"), WebMessageInfo.Types.Status.DeliveryAck)));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.MessagesUpdate, Is.Null);
            Assert.That(batch.MessagesUpsert!.Messages.Single().Status, Is.EqualTo(WebMessageInfo.Types.Status.DeliveryAck));
        }

        [Test]
        public async Task MessageUpdateThenUpsert_UpdateIsAbsorbedByTheUpsert()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("A"), WebMessageInfo.Types.Status.Read)));
            ev.Emit(BaileysEvents.MessagesUpdate, L(new MessageUpdate { Key = Key("A"), Update = new MessageUpdateModel { Starred = true } }));
            ev.Flush();
            await ev.WaitForIdleAsync();
            var updateOnly = rec.Single();
            Assert.That(updateOnly.MessagesUpdate!.Single().Update.Status, Is.EqualTo(WebMessageInfo.Types.Status.Read), "updates of one key are merged");
            Assert.That(updateOnly.MessagesUpdate!.Single().Update.Starred, Is.True);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("B"), WebMessageInfo.Types.Status.Read)));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("B")));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.All.Last();
            Assert.That(batch.MessagesUpdate, Is.Null);
            Assert.That(batch.MessagesUpsert!.Messages.Single().Status, Is.EqualTo(WebMessageInfo.Types.Status.Read));
        }

        [Test]
        public async Task MessageUpsert_KeepsTheExistingTimestamp_AndNotifyWinsOverAppend()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A", ts: 10)));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A", ts: 99)));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var upsert = rec.Single().MessagesUpsert!;
            Assert.That(upsert.Messages, Has.Length.EqualTo(1));
            Assert.That(upsert.Messages[0].MessageTimestamp, Is.EqualTo(10UL));
            Assert.That(upsert.Type, Is.EqualTo(MessageEventType.Notify));
        }

        [Test]
        public async Task MessageUpsert_OfAnotherType_ReleasesTheBufferedUpsertsFirst()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Append, Message("old")));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("new")));
            await ev.WaitForIdleAsync();

            var early = rec.Single().MessagesUpsert!;
            Assert.That(early.Type, Is.EqualTo(MessageEventType.Append));
            Assert.That(early.Messages.Single().Key.Id, Is.EqualTo("old"));

            ev.Flush();
            await ev.WaitForIdleAsync();
            var late = rec.All.Last().MessagesUpsert!;
            Assert.That(late.Type, Is.EqualTo(MessageEventType.Notify));
            Assert.That(late.Messages.Single().Key.Id, Is.EqualTo("new"));
        }

        [Test]
        public async Task MessageDelete_DropsBufferedUpsertsAndUpdates()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A"), Message("B")));
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("C"), WebMessageInfo.Types.Status.Read)));
            ev.Emit(BaileysEvents.MessagesDelete, new MessagesDeleteKeys(L(Key("A"), Key("C"))));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.MessagesUpsert!.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "B" }));
            Assert.That(batch.MessagesUpdate, Is.Null);
            Assert.That(((MessagesDeleteKeys)batch.MessagesDelete!).Keys.Select(k => k.Id), Is.EqualTo(new[] { "A", "C" }));
        }

        [Test]
        public async Task MessageDeleteAll_DropsTheBufferedMessagesOfThatChat_AndIsPassedThrough()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A"), Message("B", "other@s.whatsapp.net")));
            ev.Emit(BaileysEvents.MessagesDelete, new MessagesDeleteAll(Jid));
            await ev.WaitForIdleAsync();
            Assert.That(rec.Single().MessagesDelete, Is.EqualTo(new MessagesDeleteAll(Jid)));

            ev.Flush();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All.Last().MessagesUpsert!.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "B" }));
        }

        [Test]
        public async Task ReadUpdate_OfAnUnreadMessage_DecrementsTheBufferedChatUnreadCount()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat(Jid, unread: 2)));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("A"), WebMessageInfo.Types.Status.Read)));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpsert!.Single().UnreadCount, Is.EqualTo(1L));
        }

        [Test]
        public async Task ReadUpdate_OfOurOwnMessage_DoesNotTouchTheUnreadCount()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat(Jid, unread: 2)));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A", fromMe: true)));
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("A", fromMe: true), WebMessageInfo.Types.Status.Read)));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpsert!.Single().UnreadCount, Is.EqualTo(2L));
        }

        [Test]
        public void ConcatChats_SumsUnreadCounters_AndOverlaysTheSetMembers()
        {
            // the buffer applies this to chats.upsert / chats.update merges
            var a = new ChatModel { ID = "c", UnreadCount = 2, Name = "old", Archived = true };
            var b = new ChatModel { ID = "c", UnreadCount = 3, Name = "new" };

            var merged = ModelMerge.ConcatChats(a, b);

            Assert.That(merged!.UnreadCount, Is.EqualTo(5L));
            Assert.That(merged.Name, Is.EqualTo("new"));
            Assert.That(merged.Archived, Is.True, "members that are not set in the update are kept");
        }

        [Test]
        public async Task ChatUpsertThenUpdate_MergeAndSumUnread()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(new ChatModel { ID = "c", UnreadCount = 1, Name = "n" }));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "c", UnreadCount = 2, ConversationTimestamp = 7 }));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "d", UnreadCount = 1 }));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "d", UnreadCount = 1 }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            var chat = batch.ChatsUpsert!.Single();
            Assert.That(chat.UnreadCount, Is.EqualTo(3L));
            Assert.That(chat.ConversationTimestamp, Is.EqualTo(7UL));
            Assert.That(chat.Name, Is.EqualTo("n"));
            Assert.That(batch.ChatsUpdate!.Single().UnreadCount, Is.EqualTo(2L), "updates of the same chat are merged");
        }

        [Test]
        public async Task ChatUpsert_AbsorbsAPendingUpdate()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "c", UnreadCount = 1 }));
            ev.Emit(BaileysEvents.ChatsUpsert, L(new ChatModel { ID = "c", Name = "n", UnreadCount = 1 }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.ChatsUpdate, Is.Null);
            Assert.That(batch.ChatsUpsert!.Single().UnreadCount, Is.EqualTo(2L));
        }

        [Test]
        public async Task ChatDelete_CancelsUpsertsAndUpdates_AndAnUpsertCancelsTheDelete()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a"), Chat("b")));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "c", Name = "x" }));
            ev.Emit(BaileysEvents.ChatsDelete, L("a", "c", "b"));
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("b")));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.ChatsDelete, Is.EqualTo(new[] { "a", "c" }));
            Assert.That(batch.ChatsUpsert!.Select(c => c.ID), Is.EqualTo(new[] { "b" }));
            Assert.That(batch.ChatsUpdate, Is.Null);
        }

        [Test]
        public async Task ChatUpdate_CancelsAPendingDelete()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsDelete, L("a"));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "a", Name = "back" }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.ChatsDelete, Is.Null);
            Assert.That(batch.ChatsUpdate!.Single().Name, Is.EqualTo("back"));
        }

        [Test]
        public async Task ConditionalChatUpdate_TrueApplies_FalseIsDropped_NullSurvivesTheFlush()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            bool? later = null;
            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpdate, L<ChatModel>(
                new ChatUpdate { ID = "yes", Name = "y", Conditional = _ => true },
                new ChatUpdate { ID = "no", Name = "n", Conditional = _ => false },
                new ChatUpdate { ID = "later", Name = "l", Conditional = _ => later }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpdate!.Select(c => c.ID), Is.EqualTo(new[] { "yes" }));
            Assert.That(rec.Single().ChatsUpdate!.Single().Name, Is.EqualTo("y"));

            // the undecided one was carried into the next buffer, and is not released while its condition stays undecided
            ev.Buffer();
            ev.Emit(BaileysEvents.ContactsUpsert, L(new ContactModel { ID = "c" }));
            ev.Flush();
            await ev.WaitForIdleAsync();
            Assert.That(rec.All.Last().ChatsUpdate, Is.Null);

            // once the condition holds it is absorbed by the chat upsert
            later = true;
            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("later")));
            ev.Flush();
            await ev.WaitForIdleAsync();
            var last = rec.All.Last();
            Assert.That(last.ChatsUpdate, Is.Null);
            Assert.That(last.ChatsUpsert!.Single().Name, Is.EqualTo("l"));
        }

        [Test]
        public async Task ConditionalChatUpdate_SeesTheBufferedState()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.ChatsUpdate, L<ChatModel>(new ChatUpdate
            {
                ID = Jid,
                UnreadCount = 1,
                Conditional = view => view.HasMessageUpsert(Key("A")),
            }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpdate!.Single().UnreadCount, Is.EqualTo(1L));
        }

        [Test]
        public async Task HistorySet_MergesChunks_AndDeduplicates()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(
                new List<ContactModel> { new() { ID = "c1", Name = "One" } },
                new List<ChatModel> { Chat("a") },
                new List<WebMessageInfo> { Message("A") }, false) { Progress = 10, SyncType = HistorySync.Types.HistorySyncType.Recent });
            ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(
                new List<ContactModel> { new() { ID = "c1", Notify = "Uno" }, new() { ID = "c2", Name = "Two" } },
                new List<ChatModel> { Chat("a"), Chat("b") },
                new List<WebMessageInfo> { Message("A"), Message("B") }, true) { Progress = 20, SyncType = HistorySync.Types.HistorySyncType.Recent });
            ev.Flush();
            await ev.WaitForIdleAsync();

            var set = rec.Single().MessagingHistorySet!;
            Assert.That(set.Chats.Select(c => c.ID), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(set.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(set.Contacts.Select(c => c.ID), Is.EqualTo(new[] { "c1", "c2" }));
            Assert.That(set.Contacts[0].Name, Is.EqualTo("One"));
            Assert.That(set.Contacts[0].Notify, Is.EqualTo("Uno"), "contacts are overlaid");
            Assert.That(set.IsLatest, Is.True, "isLatest is OR-ed");
            Assert.That(set.Progress, Is.EqualTo(20u), "progress is last-wins");
        }

        [Test]
        public async Task HistorySet_WithoutSyncType_DoesNotResetTheSyncState()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(
                new List<ContactModel>(), new List<ChatModel> { Chat("a") }, new List<WebMessageInfo> { Message("A") }, false)
            { Progress = 10, ChunkOrder = 3, PeerDataRequestSessionId = "S1", SyncType = HistorySync.Types.HistorySyncType.Recent });
            // an imported group history bundle: no syncType, so none of the sync fields is taken over
            ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(
                new List<ContactModel>(), new List<ChatModel>(), new List<WebMessageInfo> { Message("B") }, false)
            { Progress = 99, ChunkOrder = 9, PeerDataRequestSessionId = "S2" });
            ev.Flush();
            await ev.WaitForIdleAsync();

            var set = rec.Single().MessagingHistorySet!;
            Assert.That(set.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(set.SyncType, Is.EqualTo(HistorySync.Types.HistorySyncType.Recent));
            Assert.That(set.Progress, Is.EqualTo(10u));
            Assert.That(set.ChunkOrder, Is.EqualTo(3u));
            Assert.That(set.PeerDataRequestSessionId, Is.EqualTo("S1"));
        }

        [Test]
        public async Task HistorySet_AbsorbsLaterChatUpsertsUpdatesAndMessageUpserts()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "a", Name = "pending" }));
            ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(new List<ContactModel>(), new List<ChatModel> { Chat("a", 1) }, new List<WebMessageInfo> { Message("A") }, false));
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a", 1)));
            ev.Emit(BaileysEvents.ChatsUpdate, L(new ChatModel { ID = "a", ConversationTimestamp = 5 }));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A", ts: 50)));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.ChatsUpsert, Is.Null);
            Assert.That(batch.ChatsUpdate, Is.Null);
            Assert.That(batch.MessagesUpsert, Is.Null, "the upsert replaced the history message in place");
            var chat = batch.MessagingHistorySet!.Chats.Single();
            Assert.That(chat.Name, Is.EqualTo("pending"));
            Assert.That(chat.UnreadCount, Is.EqualTo(2L));
            Assert.That(chat.ConversationTimestamp, Is.EqualTo(5UL));
            Assert.That(batch.MessagingHistorySet!.Messages.Single().MessageTimestamp, Is.EqualTo(1UL), "the history message keeps its timestamp");
        }

        [Test]
        public async Task HistorySet_RepeatedAcrossFlushes_IsDeduplicatedByTheHistoryCache()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            for (var i = 0; i < 2; i++)
            {
                ev.Buffer();
                ev.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(new List<ContactModel>(), new List<ChatModel> { Chat("a") }, new List<WebMessageInfo> { Message("A") }, false));
                ev.Flush();
            }
            await ev.WaitForIdleAsync();

            var sets = rec.All;
            Assert.That(sets[0].MessagingHistorySet!.Chats, Has.Count.EqualTo(1));
            Assert.That(sets[1].MessagingHistorySet!.Chats, Is.Empty);
            Assert.That(sets[1].MessagingHistorySet!.Messages, Is.Empty);
        }

        [Test]
        public async Task ContactUpsertAndUpdate_AreMerged()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ContactsUpdate, L(new ContactModel { ID = "u", Notify = "pushname" }));
            ev.Emit(BaileysEvents.ContactsUpdate, L(new ContactModel { ID = "u", Status = "busy" }));
            ev.Emit(BaileysEvents.ContactsUpsert, L(new ContactModel { ID = "s", Name = "saved" }));
            ev.Emit(BaileysEvents.ContactsUpdate, L(new ContactModel { ID = "s", Notify = "later" }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            var update = batch.ContactsUpdate!.Single();
            Assert.That((update.Notify, update.Status), Is.EqualTo(("pushname", "busy")));
            var upsert = batch.ContactsUpsert!.Single();
            Assert.That((upsert.Name, upsert.Notify), Is.EqualTo(("saved", "later")), "an update after an upsert is folded into it");
        }

        [Test]
        public async Task ContactUpsert_AbsorbsAPendingUpdate()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ContactsUpdate, L(new ContactModel { ID = "u", Notify = "push", Status = "s" }));
            ev.Emit(BaileysEvents.ContactsUpsert, L(new ContactModel { ID = "u", Notify = "newer" }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.ContactsUpdate, Is.Null);
            Assert.That((batch.ContactsUpsert!.Single().Notify, batch.ContactsUpsert!.Single().Status), Is.EqualTo(("newer", "s")));
        }

        [Test]
        public async Task Reactions_AreAppliedToABufferedUpsert_OtherwiseAccumulated()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.MessagesReaction, L(
                new MessageReactionModel(new Message.Types.ReactionMessage { Text = "+1", Key = Key("A") }, Key("A")),
                new MessageReactionModel(new Message.Types.ReactionMessage { Text = "-1", Key = Key("Z") }, Key("Z"))));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.MessagesUpsert!.Messages.Single().Reactions.Select(r => r.Text), Is.EqualTo(new[] { "+1" }));
            Assert.That(batch.MessagesReaction!.Single().Key.Id, Is.EqualTo("Z"));
        }

        [Test]
        public async Task Receipts_AreMergedPerUser_AppliedToABufferedUpsert_OtherwiseAccumulated()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A", fromMe: true)));
            ev.Emit(BaileysEvents.MessageReceiptUpdate, L(
                new MessageReceiptUpdate(Key("A", fromMe: true), new UserReceipt { UserJid = "u1", ReceiptTimestamp = 5 }),
                new MessageReceiptUpdate(Key("A", fromMe: true), new UserReceipt { UserJid = "u1", ReadTimestamp = 9 }),
                new MessageReceiptUpdate(Key("Z", fromMe: true), new UserReceipt { UserJid = "u1", ReceiptTimestamp = 1 }),
                new MessageReceiptUpdate(Key("Z", fromMe: true), new UserReceipt { UserJid = "u1", ReadTimestamp = 2 })));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            var applied = batch.MessagesUpsert!.Messages.Single().UserReceipt.Single();
            Assert.That((applied.ReceiptTimestamp, applied.ReadTimestamp), Is.EqualTo((5L, 9L)));
            var pending = batch.MessageReceiptUpdate!.Single();
            Assert.That((pending.Key.Id, pending.Receipt.ReceiptTimestamp, pending.Receipt.ReadTimestamp), Is.EqualTo(("Z", 1L, 2L)));
        }

        [Test]
        public async Task GroupUpdates_AreMergedPerGroup()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.GroupsUpdate, L(new GroupMetadataModel { ID = "g", Subject = "one" }));
            ev.Emit(BaileysEvents.GroupsUpdate, L(new GroupMetadataModel { ID = "g", Desc = "desc" }, new GroupMetadataModel { ID = "h", Subject = "h" }));
            ev.Emit(BaileysEvents.GroupsUpdate, L(new GroupMetadataModel { ID = "g", Subject = "two" }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            var updates = rec.Single().GroupsUpdate!;
            Assert.That(updates.Select(g => g.ID), Is.EqualTo(new[] { "g", "h" }));
            Assert.That((updates[0].Subject, updates[0].Desc), Is.EqualTo(("two", "desc")));
        }

        // ---- timers ---------------------------------------------------------------------------------------------------------

        [Test]
        public async Task SafetyFlush_ReleasesTheBufferAfter30Seconds()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);
            var rec = await Record(ev);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a")));

            time.Advance(TimeSpan.FromSeconds(29));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty);
            Assert.That(ev.IsBuffering, Is.True);

            time.Advance(TimeSpan.FromSeconds(2));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
            Assert.That(ev.IsBuffering, Is.False);
        }

        [Test]
        public async Task SafetyFlush_IsCancelledByAnExplicitFlush()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);
            var rec = await Record(ev);

            ev.Buffer();
            ev.Flush();
            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a")));
            time.Advance(TimeSpan.FromSeconds(29));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty, "the second buffer got its own 30 s window");
            time.Advance(TimeSpan.FromSeconds(2));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task CreateBufferedFunction_BuffersUntilTheWorkIsDone_ThenFlushesAfterTheDebounce()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);
            var rec = await Record(ev);
            var gate = new TaskCompletionSource();

            var buffered = ev.CreateBufferedFunction<int, string>(async n =>
            {
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a" + n)));
                await gate.Task;
                return "done" + n;
            });

            var call = buffered(1);
            Assert.That(ev.IsBuffering, Is.True);
            gate.SetResult();
            Assert.That(await call, Is.EqualTo("done1"));

            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty, "waits for the debounce so nested buffers can join");
            time.Advance(TimeSpan.FromMilliseconds(99));
            Assert.That(ev.IsBuffering, Is.True);
            time.Advance(TimeSpan.FromMilliseconds(2));
            await ev.WaitForIdleAsync();

            Assert.That(rec.Single().ChatsUpsert!.Single().ID, Is.EqualTo("a1"));
            Assert.That(ev.IsBuffering, Is.False);
        }

        [Test]
        public async Task CreateBufferedFunction_Overlapping_FlushesOnlyAfterTheLastFinished()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);
            var rec = await Record(ev);
            var first = new TaskCompletionSource();
            var second = new TaskCompletionSource();

            var f1 = ev.CreateBufferedFunction(async () => { ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("one"))); await first.Task; });
            var f2 = ev.CreateBufferedFunction(async () => { ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("two"))); await second.Task; });

            var t1 = f1();
            var t2 = f2();
            first.SetResult();
            await t1;
            time.Advance(TimeSpan.FromMilliseconds(500));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Is.Empty, "the second call is still running");

            second.SetResult();
            await t2;
            time.Advance(TimeSpan.FromMilliseconds(150));
            await ev.WaitForIdleAsync();
            Assert.That(rec.Single().ChatsUpsert!.Select(c => c.ID), Is.EqualTo(new[] { "one", "two" }));
        }

        [Test]
        public async Task CreateBufferedFunction_FlushesAlsoWhenTheWorkThrows()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);
            var rec = await Record(ev);

            var buffered = ev.CreateBufferedFunction<int>(() =>
            {
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a")));
                throw new InvalidOperationException("boom");
            });

            Assert.ThrowsAsync<InvalidOperationException>(async () => await buffered());
            time.Advance(TimeSpan.FromMilliseconds(150));
            await ev.WaitForIdleAsync();
            Assert.That(rec.All, Has.Count.EqualTo(1));
        }

        // ---- handler isolation ----------------------------------------------------------------------------------------------

        [Test]
        public async Task AThrowingHandler_IsIsolated_AndReported()
        {
            using var ev = NewEmitter();
            var errors = new ConcurrentQueue<Exception>();
            ev.HandlerError += (_, ex) => errors.Enqueue(ex);
            var received = new ConcurrentQueue<string>();

            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(_ => throw new InvalidOperationException("bad handler")));
            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(c => received.Enqueue(c[0].ID)));

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("2")));
            await ev.WaitForIdleAsync();

            Assert.That(received, Is.EqualTo(new[] { "1", "2" }), "the good handler is unaffected and keeps getting events");
            Assert.That(errors, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task AThrowingSyncOrAsyncHandler_NeverReachesTheProducer()
        {
            using var ev = NewEmitter();
            ev.Process(async (EventBatch _) => { await Task.Yield(); throw new InvalidOperationException("async bad"); });
            ev.Process((Action<EventBatch>)(_ => throw new InvalidOperationException("sync bad")));

            Assert.DoesNotThrow(() => ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1"))));
            await ev.WaitForIdleAsync();
        }

        [Test]
        public async Task ASlowHandler_DoesNotBlockTheProducer_OrOtherHandlers()
        {
            using var ev = NewEmitter();
            var release = new TaskCompletionSource();
            var started = new TaskCompletionSource();
            var fast = new ConcurrentQueue<string>();

            ev.On(BaileysEvents.ChatsUpsert, async c =>
            {
                started.TrySetResult();
                await release.Task;
            });
            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(c => fast.Enqueue(c[0].ID)));

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // the first handler is blocked: emitting (also from another thread, also a flush) must not wait for it
            var emitter = Task.Run(() =>
            {
                ev.Buffer();
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("2")));
                ev.Flush();
            });
            await emitter.WaitAsync(TimeSpan.FromSeconds(5));

            SpinWait.SpinUntil(() => fast.Count == 2, TimeSpan.FromSeconds(5));
            Assert.That(fast, Is.EqualTo(new[] { "1", "2" }));

            release.SetResult();
            await ev.WaitForIdleAsync();
        }

        [Test]
        public async Task AHandler_CanEmitReentrantly_WithoutDeadlock()
        {
            using var ev = NewEmitter();
            var seen = new ConcurrentQueue<string>();

            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(c =>
            {
                seen.Enqueue(c[0].ID);
                if (c[0].ID == "1")
                {
                    // from inside a handler: emit, buffer and flush
                    ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("2")));
                    ev.Buffer();
                    ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("3")));
                    ev.Flush();
                }
            }));

            var emit = Task.Run(() => ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1"))));
            await emit.WaitAsync(TimeSpan.FromSeconds(5));
            await ev.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(seen, Is.EqualTo(new[] { "1", "2", "3" }));
        }

        [Test]
        public async Task Handlers_NeverRunOnTheEmittingThread()
        {
            using var ev = NewEmitter();
            var handlerThread = new TaskCompletionSource<int>();

            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(_ => handlerThread.TrySetResult(Environment.CurrentManagedThreadId)));
            var emitThread = -1;
            await Task.Run(() =>
            {
                emitThread = Environment.CurrentManagedThreadId;
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
                // hold this thread so a synchronous (inline) handler would have to run on it
                Thread.Sleep(50);
            });

            Assert.That(await handlerThread.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.Not.EqualTo(emitThread));
        }

        [Test]
        public async Task EachSubscription_SeesEventsInEmitOrder()
        {
            using var ev = NewEmitter();
            var seen = new ConcurrentQueue<int>();
            ev.On(BaileysEvents.ChatsUpsert, async c =>
            {
                await Task.Yield();
                seen.Enqueue(int.Parse(c[0].ID));
            });

            for (var i = 0; i < 200; i++)
                ev.Emit(BaileysEvents.ChatsUpsert, L(Chat(i.ToString())));
            await ev.WaitForIdleAsync();

            Assert.That(seen, Is.EqualTo(Enumerable.Range(0, 200)));
        }

        [Test]
        public async Task Unsubscribing_StopsDelivery_AndIsSafeFromInsideAHandler()
        {
            using var ev = NewEmitter();
            var count = 0;
            IDisposable? sub = null;
            sub = ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)(_ =>
            {
                Interlocked.Increment(ref count);
                sub!.Dispose();
            }));

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
            await ev.WaitForIdleAsync();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("2")));
            await ev.WaitForIdleAsync();

            Assert.That(count, Is.EqualTo(1));
        }

        [Test]
        public async Task WaitForIdle_FromInsideAHandler_ReturnsImmediately()
        {
            using var ev = NewEmitter();
            var done = new TaskCompletionSource<bool>();
            ev.On(BaileysEvents.ChatsUpsert, async c =>
            {
                await ev.WaitForIdleAsync(); // would wait for itself
                done.TrySetResult(true);
            });

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
            Assert.That(await done.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        }

        // ---- Process / On ---------------------------------------------------------------------------------------------------

        [Test]
        public async Task Process_ReceivesTheConsolidatedBatchInOneCallback_OnReceivesItsOwnEvent()
        {
            using var ev = NewEmitter();
            var batches = new ConcurrentQueue<EventBatch>();
            var chats = new ConcurrentQueue<IReadOnlyList<ChatModel>>();
            ev.Process((Func<EventBatch, Task>)(b => { batches.Enqueue(b); return Task.CompletedTask; }));
            ev.On(BaileysEvents.ChatsUpsert, (Action<IReadOnlyList<ChatModel>>)chats.Enqueue);

            ev.Buffer();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("a")));
            ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(BaileysEvents.ContactsUpsert, L(new ContactModel { ID = "c" }));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(batches, Has.Count.EqualTo(1));
            Assert.That(batches.Single().Count, Is.EqualTo(3));
            Assert.That(chats.Single().Single().ID, Is.EqualTo("a"));
        }

        [Test]
        public async Task EventBatch_ExposesTypedAccess()
        {
            using var ev = NewEmitter();
            var rec = await Record(ev);
            ev.Emit(BaileysEvents.PresenceUpdate, new PresenceModel { ID = "p" });
            await ev.WaitForIdleAsync();

            var batch = rec.Single();
            Assert.That(batch.Get(BaileysEvents.PresenceUpdate)!.ID, Is.EqualTo("p"));
            Assert.That(batch.Has(BaileysEvents.ChatsUpsert), Is.False);
            Assert.That(batch.TryGet(BaileysEvents.CredsUpdate, out _), Is.False);
        }

        [Test]
        public async Task WaitForEvent_CompletesOnAMatchingPayload_AndTimesOut()
        {
            var time = new FakeTimeProvider();
            using var ev = NewEmitter(time);

            var wait = ev.WaitForEvent(BaileysEvents.ConnectionUpdate, u => u.Connection == WAConnectionState.Open, TimeSpan.FromSeconds(10));
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Qr = "x" });
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Connection = WAConnectionState.Open });
            Assert.That((await wait).Connection, Is.EqualTo(WAConnectionState.Open));

            var never = ev.WaitForEvent(BaileysEvents.ConnectionUpdate, u => u.Connection == WAConnectionState.Close, TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(11));
            Assert.ThrowsAsync<TimeoutException>(async () => await never);
        }

        [Test]
        public async Task DisposeAsync_DrainsQueuedEvents_AndStopsAcceptingNewOnes()
        {
            var ev = NewEmitter();
            var seen = new ConcurrentQueue<string>();
            ev.On(BaileysEvents.ChatsUpsert, async c =>
            {
                await Task.Delay(20);
                seen.Enqueue(c[0].ID);
            });

            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("1")));
            await ev.DisposeAsync();
            ev.Emit(BaileysEvents.ChatsUpsert, L(Chat("2")));
            await Task.Delay(50);

            Assert.That(seen, Is.EqualTo(new[] { "1" }));
        }

        // ---- legacy stores --------------------------------------------------------------------------------------------------

        [Test]
        public async Task LegacyStores_StillReceiveTheirEvents()
        {
            using var ev = NewEmitter();
            var messages = new ConcurrentQueue<MessageEventModel>();
            var chats = new ConcurrentQueue<ChatModel[]>();
            var contacts = new ConcurrentQueue<ContactModel[]>();
            var histories = new ConcurrentQueue<MessageHistoryModel[]>();
            var creds = new ConcurrentQueue<AuthenticationCreds>();
            var presences = new ConcurrentQueue<PresenceModel>();
            var reactions = new ConcurrentQueue<MessageReactionModel>();
            var groups = new ConcurrentQueue<GroupMetadataModel>();
            var participants = new ConcurrentQueue<GroupParticipantUpdateModel>();
            var sync = new ConcurrentQueue<SyncState>();
            ev.Message.Upsert += (_, m) => messages.Enqueue(m);
            ev.Chats.Upsert += (_, c) => chats.Enqueue(c);
            ev.Contacts.Update += (_, c) => contacts.Enqueue(c);
            ev.MessageHistory.Set += (_, h) => histories.Enqueue(h);
            ev.Auth.Update += (_, c) => creds.Enqueue(c);
            ev.Presence.Update += (_, p) => presences.Enqueue(p);
            ev.Reaction.React += (_, r) => reactions.Enqueue(r);
            ev.Group.Upsert += (_, g) => groups.Enqueue(g);
            ev.GroupParticipant.Update += (_, g) => participants.Enqueue(g);
            ev.SyncData.Update += (_, s) => sync.Enqueue(s);

            var authCreds = AuthenticationUtils.InitAuthCreds();
            ev.Emit(EmitType.Update, authCreds);
            ev.Emit(EmitType.Update, new PresenceModel { ID = "p" });
            ev.Emit(EmitType.Reaction, new MessageReactionModel(new Message.Types.ReactionMessage { Text = "x" }, Key("A")));
            ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g" });
            ev.Emit(EmitType.Update, new GroupParticipantUpdateModel("g", "u", "add"));
            ev.Emit(EmitType.Update, new SyncState { Msg = "m", Progress = 3 });
            ev.Buffer();
            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            ev.Emit(EmitType.Upsert, Chat("1@g.us"));
            ev.Emit(EmitType.Update, new ContactModel { ID = "c", Notify = "n" });
            ev.Emit(EmitType.Set, new MessageHistoryModel(new List<ContactModel>(), new List<ChatModel>(), new List<WebMessageInfo> { Message("H") }, true));
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(creds.Single(), Is.SameAs(authCreds));
            Assert.That(presences.Single().ID, Is.EqualTo("p"));
            Assert.That(reactions.Single().ReactionMessage.Text, Is.EqualTo("x"));
            Assert.That(groups.Single().ID, Is.EqualTo("g"));
            Assert.That(participants.Single().Action, Is.EqualTo("add"));
            Assert.That(sync.Single().Progress, Is.EqualTo(3u));
            Assert.That(messages.Single().Messages.Single().Key.Id, Is.EqualTo("A"));
            Assert.That(chats.Single().Single().ID, Is.EqualTo("1@g.us"));
            Assert.That(contacts.Single().Single().Notify, Is.EqualTo("n"));
            Assert.That(histories.Single().Single().Messages.Single().Key.Id, Is.EqualTo("H"));
        }

        [Test]
        public async Task LegacyConnectionStore_DeliversMergedSnapshots_QrOnlyOnItsOwnUpdate()
        {
            using var ev = NewEmitter();
            var states = new ConcurrentQueue<ConnectionState>();
            ev.Connection.Update += (_, s) => states.Enqueue(s);

            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Connection = WAConnectionState.Connecting, ReceivedPendingNotifications = false, Qr = null });
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Qr = "the-qr" });
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { ReceivedPendingNotifications = true });
            ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Connection = WAConnectionState.Open });
            await ev.WaitForIdleAsync();

            var list = states.ToList();
            Assert.That(list.Select(s => s.Connection), Is.EqualTo(new[] { WAConnectionState.Connecting, WAConnectionState.Connecting, WAConnectionState.Connecting, WAConnectionState.Open }),
                "a QR-only update no longer looks like a connection change");
            Assert.That(list.Select(s => s.QR), Is.EqualTo(new string?[] { null, "the-qr", null, null }));
            Assert.That(list[3].ReceivedPendingNotifications, Is.True);
        }

        [Test]
        public async Task LegacyStores_OneThrowingHandlerDoesNotStopTheOthers()
        {
            using var ev = NewEmitter();
            var good = new ConcurrentQueue<string>();
            ev.Chats.Upsert += (_, _) => throw new InvalidOperationException("bad");
            ev.Chats.Upsert += (_, c) => good.Enqueue(c[0].ID);

            ev.Emit(EmitType.Upsert, Chat("1"));
            await ev.WaitForIdleAsync();

            Assert.That(good, Is.EqualTo(new[] { "1" }));
        }

        [Test]
        public async Task LegacyMessageUpdate_GetsFullMessages_AndLegacyChatDeleteGetsModels()
        {
            using var ev = NewEmitter();
            var updates = new ConcurrentQueue<WebMessageInfo[]>();
            var deletes = new ConcurrentQueue<ChatModel[]>();
            var messageDeletes = new ConcurrentQueue<WebMessageInfo[]>();
            ev.Message.Update += (_, m) => updates.Enqueue(m);
            ev.Chats.Delete += (_, c) => deletes.Enqueue(c);
            ev.Message.Delete += (_, m) => messageDeletes.Enqueue(m);

            var starred = Message("A");
            starred.Starred = true;
            ev.Emit(EmitType.Update, new MessageEventModel(MessageEventType.Update, starred));
            ev.Emit(BaileysEvents.MessagesUpdate, L(StatusUpdate(Key("B"), WebMessageInfo.Types.Status.Read))); // no snapshot: not for legacy consumers
            ev.Emit(EmitType.Delete, Chat("gone"));
            ev.Emit(EmitType.Delete, new MessageEventModel(MessageEventType.Delete, Message("D")));
            await ev.WaitForIdleAsync();

            Assert.That(updates.Single().Single().Starred, Is.True);
            Assert.That(deletes.Single().Single().ID, Is.EqualTo("gone"));
            Assert.That(messageDeletes.Single().Single().Key.Id, Is.EqualTo("D"));
        }

        [Test]
        public async Task LegacyReceiptStore_MapsTheGroupReceiptShape()
        {
            using var ev = NewEmitter();
            var received = new ConcurrentQueue<MessageReceipt[]>();
            ev.Receipt.Update += (_, r) => received.Enqueue(r);

            ev.Emit(EmitType.Update, new MessageReceipt { MessageID = "A", RemoteJid = "g@g.us", Status = WebMessageInfo.Types.Status.Read, Time = 42 });
            await ev.WaitForIdleAsync();

            var receipt = received.Single().Single();
            Assert.That((receipt.MessageID, receipt.RemoteJid, receipt.Status, receipt.Time), Is.EqualTo(("A", "g@g.us", WebMessageInfo.Types.Status.Read, 42L)));
        }
    }
}
