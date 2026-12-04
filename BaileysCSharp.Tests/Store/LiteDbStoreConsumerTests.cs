using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using Proto;
using System.Diagnostics;

namespace BaileysCSharp.Tests.Store
{
    /// <summary>The store as a pure consumer of the emitter: unread semantics, atomic batches, persistence, scale.</summary>
    public class LiteDbStoreConsumerTests
    {
        private static DefaultLogger Quiet => new() { Level = LogLevel.Fatal };

        private static WebMessageInfo Msg(string id, string jid = "1@s.whatsapp.net", ulong ts = 1) => new()
        {
            Key = new MessageKey { RemoteJid = jid, Id = id, FromMe = false },
            Message = new Message { Conversation = "hi " + id },
            MessageTimestamp = ts
        };

        private sealed class Rig : IDisposable
        {
            public TestFixtures Fx { get; } = TestFixtures.Empty();
            public EventEmitter Ev { get; } = new(Quiet);
            public LiteDbStore Store { get; }
            public int Batches;
            private readonly IDisposable counter;

            public Rig(string? folder = null)
            {
                Store = new LiteDbStore(folder ?? Fx.Root, Quiet);
                Store.Bind(Ev);
                counter = Ev.Process(_ => Interlocked.Increment(ref Batches));
            }

            public async Task Idle() => await Ev.WaitForIdleAsync();

            public void Dispose()
            {
                counter.Dispose();
                Store.Dispose();
                Ev.Dispose();
                Fx.Dispose();
            }
        }

        private static void NotifyMessage(EventEmitter ev, string id, string jid, ulong ts)
        {
            // what the library emits per incoming notify message: messages.upsert plus the +1 delta chats.update of ProcessMessageUtil
            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg(id, jid, ts)));
            ev.Emit(EmitType.Update, new ChatModel { ID = jid, ConversationTimestamp = ts, UnreadCount = 1 });
        }

        [Test]
        public async Task UnreadCount_AfterBufferedNotifyMessages_IsNotDoubleCounted_AndStoreEmitsNothing()
        {
            using var rig = new Rig();
            rig.Ev.Buffer();
            NotifyMessage(rig.Ev, "A", "5@s.whatsapp.net", 10);
            NotifyMessage(rig.Ev, "B", "5@s.whatsapp.net", 11);
            NotifyMessage(rig.Ev, "C", "5@s.whatsapp.net", 12);
            rig.Ev.Flush();
            await rig.Idle();

            var chat = rig.Store.GetChat("5@s.whatsapp.net")!;
            Assert.That(chat.UnreadCount, Is.EqualTo(3L));
            Assert.That(chat.ConversationTimestamp, Is.EqualTo(12UL));
            Assert.That(rig.Store.CountMessages("1@s.whatsapp.net") + rig.Store.CountMessages("5@s.whatsapp.net"), Is.EqualTo(3));

            // a second round on the existing chat adds a delta (also when applied unbuffered, one batch per event)
            NotifyMessage(rig.Ev, "D", "5@s.whatsapp.net", 13);
            NotifyMessage(rig.Ev, "E", "5@s.whatsapp.net", 14);
            await rig.Idle();
            Assert.That(rig.Store.GetChat("5@s.whatsapp.net")!.UnreadCount, Is.EqualTo(5L));

            // 1 buffered batch + 4 unbuffered ones were emitted by the test; the store added none
            await Task.Delay(100);
            await rig.Idle();
            Assert.That(rig.Batches, Is.EqualTo(1 + 4));
        }

        [Test]
        public async Task ChatUpdate_UnreadIsDeltaOnExistingUpsert_OtherFieldsOverlay_NegativeAssigns()
        {
            using var rig = new Rig();
            rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "c@s.whatsapp.net", Name = "Chat", ConversationTimestamp = 5, UnreadCount = 10 });
            rig.Ev.Emit(EmitType.Update, new ChatModel { ID = "c@s.whatsapp.net", UnreadCount = 2 });
            await rig.Idle();
            var chat = rig.Store.GetChat("c@s.whatsapp.net")!;
            Assert.That(chat.UnreadCount, Is.EqualTo(12L));
            Assert.That(chat.Name, Is.EqualTo("Chat"), "an update without a name keeps it");
            Assert.That(chat.ConversationTimestamp, Is.EqualTo(5UL), "an update without a timestamp keeps it");

            rig.Ev.Emit(EmitType.Update, new ChatModel { ID = "c@s.whatsapp.net", Name = "Renamed" });
            await rig.Idle();
            chat = rig.Store.GetChat("c@s.whatsapp.net")!;
            Assert.That(chat.UnreadCount, Is.EqualTo(12L), "a null unread in an update leaves the count");
            Assert.That(chat.Name, Is.EqualTo("Renamed"));

            rig.Ev.Emit(EmitType.Update, new ChatModel { ID = "c@s.whatsapp.net", UnreadCount = -1L });
            await rig.Idle();
            Assert.That(rig.Store.GetChat("c@s.whatsapp.net")!.UnreadCount, Is.EqualTo(-1L), "marked unread survives persistence");
        }


        [Test]
        public async Task MarkRead_AfterBufferedNotifyMessages_ClearsTheStoredCount()
        {
            using var rig = new Rig();
            rig.Ev.Buffer();
            NotifyMessage(rig.Ev, "A", "5@s.whatsapp.net", 10);
            NotifyMessage(rig.Ev, "B", "5@s.whatsapp.net", 11);
            rig.Ev.Flush();
            await rig.Idle();
            Assert.That(rig.Store.GetChat("5@s.whatsapp.net")!.UnreadCount, Is.EqualTo(2L));

            // markChatAsRead action: unreadCount 0 (ChatUtils emits `read ? 0 : -1`)
            rig.Ev.Emit(EmitType.Update, new ChatModel { ID = "5@s.whatsapp.net", UnreadCount = 0 });
            await rig.Idle();
            Assert.That(rig.Store.GetChat("5@s.whatsapp.net")!.UnreadCount, Is.EqualTo(0L));
            Assert.That(rig.Store.GetChat("5@s.whatsapp.net")!.ConversationTimestamp, Is.EqualTo(11UL), "other fields untouched");
        }

        [Test]
        public void OldDocuments_WithNumericUnreadCount_StillRead()
        {
            using var fx = TestFixtures.Empty();
            Directory.CreateDirectory(fx.Root);
            using (var db = new LiteDB.LiteDatabase(Path.Combine(fx.Root, LiteDbStore.DatabaseFileName)))
            {
                var col = db.GetCollection("ChatModel");
                // shapes written by the old ulong property: LiteDB stores ulong as Int64 (a wrapped -1 is Int64 -1); absent when never set
                col.Insert(new LiteDB.BsonDocument { ["_id"] = "a@s.whatsapp.net", ["UnreadCount"] = new LiteDB.BsonValue(7L), ["Name"] = "int64" });
                col.Insert(new LiteDB.BsonDocument { ["_id"] = "c@s.whatsapp.net", ["UnreadCount"] = new LiteDB.BsonValue(-1L), ["Name"] = "marked" });
                col.Insert(new LiteDB.BsonDocument { ["_id"] = "d@s.whatsapp.net", ["UnreadCount"] = new LiteDB.BsonValue(0L), ["Name"] = "zero" });
                col.Insert(new LiteDB.BsonDocument { ["_id"] = "e@s.whatsapp.net", ["Name"] = "missing" });
            }

            using var store = new LiteDbStore(fx.Root, Quiet);
            Assert.That(store.GetChat("a@s.whatsapp.net")!.UnreadCount, Is.EqualTo(7L));
            Assert.That(store.GetChat("c@s.whatsapp.net")!.UnreadCount, Is.EqualTo(-1L));
            Assert.That(store.GetChat("d@s.whatsapp.net")!.UnreadCount, Is.EqualTo(0L));
            Assert.That(store.GetChat("e@s.whatsapp.net")!.UnreadCount, Is.Null);
            Assert.That(store.GetChat("a@s.whatsapp.net")!.Name, Is.EqualTo("int64"));

            // and they are updatable
            var update = new ChatModel { ID = "a@s.whatsapp.net", UnreadCount = 2 };
            store.ApplyBatch(EventBatch.Single(BaileysEvents.ChatsUpdate, (IReadOnlyList<ChatModel>)new[] { update }));
            Assert.That(store.GetChat("a@s.whatsapp.net")!.UnreadCount, Is.EqualTo(9L));
        }
        [Test]
        public async Task Upserts_UpdateFields_ForChatsContactsGroupsMessages()
        {
            using var rig = new Rig();
            rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "c@s.whatsapp.net", Name = "one" });
            rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "c@s.whatsapp.net", Name = "two" });
            rig.Ev.Emit(EmitType.Upsert, new ContactModel { ID = "p@s.whatsapp.net", Name = "Pat", Notify = "p" });
            rig.Ev.Emit(EmitType.Update, new ContactModel { ID = "p@s.whatsapp.net", Notify = "Patrick" });
            rig.Ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g@g.us", Subject = "s1" });
            rig.Ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g@g.us", Subject = "s2" });
            rig.Ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Append, Msg("M")));
            var edited = Msg("M");
            edited.Status = WebMessageInfo.Types.Status.Read;
            rig.Ev.Emit(EmitType.Update, new MessageEventModel(MessageEventType.Update, edited));
            await rig.Idle();

            Assert.That(rig.Store.GetChat("c@s.whatsapp.net")!.Name, Is.EqualTo("two"));
            var contact = rig.Store.GetContact("p@s.whatsapp.net")!;
            Assert.That(contact.Notify, Is.EqualTo("Patrick"));
            Assert.That(contact.Name, Is.EqualTo("Pat"), "contact update merges");
            Assert.That(rig.Store.GetGroup("g@g.us")!.Subject, Is.EqualTo("s2"));
            Assert.That(rig.Store.GetMessage("M")!.ToMessageInfo().Status, Is.EqualTo(WebMessageInfo.Types.Status.Read));
            Assert.That(rig.Store.GetAllContact().Select(x => x.ID), Is.EqualTo(new[] { "p@s.whatsapp.net" }));
        }

        [Test]
        public async Task Deletes_RemoveChatsAndMessages()
        {
            using var rig = new Rig();
            rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "c@s.whatsapp.net" });
            rig.Ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("A", "x@s.whatsapp.net"), Msg("B", "x@s.whatsapp.net"), Msg("C", "y@s.whatsapp.net")));
            await rig.Idle();

            rig.Ev.Emit(EmitType.Delete, new ChatModel { ID = "c@s.whatsapp.net" });
            rig.Ev.Emit(EmitType.Delete, new MessageEventModel(MessageEventType.Delete, Msg("A", "x@s.whatsapp.net")));
            await rig.Idle();
            Assert.That(rig.Store.GetChat("c@s.whatsapp.net"), Is.Null);
            Assert.That(rig.Store.GetMessage("A"), Is.Null);
            Assert.That(rig.Store.GetMessage("B"), Is.Not.Null);

            rig.Ev.Emit(BaileysEvents.MessagesDelete, (MessagesDelete)new MessagesDeleteAll("x@s.whatsapp.net"));
            await rig.Idle();
            Assert.That(rig.Store.CountMessages("x@s.whatsapp.net"), Is.EqualTo(0));
            Assert.That(rig.Store.GetMessage("C"), Is.Not.Null, "other chats are untouched");
        }

        [Test]
        public async Task Batch_IsAtomic_ThrowMidBatchAppliesNothing_AndStoreStaysUsable()
        {
            using var rig = new Rig();
            var batch = EventBatch.Single(BaileysEvents.ChatsUpsert, (IReadOnlyList<ChatModel>)new[] { new ChatModel { ID = "ok@s.whatsapp.net", Name = "x" } });
            batch.Set(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, Msg("OK")));
            batch.Set(BaileysEvents.GroupsUpsert, (IReadOnlyList<GroupMetadataModel>)new[] { new GroupMetadataModel { ID = null! } });

            Assert.Catch(() => rig.Store.ApplyBatch(batch));
            Assert.That(rig.Store.GetChat("ok@s.whatsapp.net"), Is.Null, "chat of the failed batch rolled back");
            Assert.That(rig.Store.GetMessage("OK"), Is.Null, "message of the failed batch rolled back");

            // through the emitter the failure is logged and swallowed, and the next batch still applies
            rig.Ev.Buffer();
            rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "next@s.whatsapp.net" });
            rig.Ev.Flush();
            await rig.Idle();
            Assert.That(rig.Store.GetChat("next@s.whatsapp.net"), Is.Not.Null);
            Assert.That(rig.Store.GetChat("ok@s.whatsapp.net"), Is.Null);
        }

        [Test]
        public async Task Reopen_ReadsPersistedData()
        {
            using var fx = TestFixtures.Empty();
            using (var rig = new Rig(fx.Root))
            {
                rig.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "c@s.whatsapp.net", Name = "kept", UnreadCount = 4 });
                rig.Ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("A", "c@s.whatsapp.net")));
                rig.Ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g@g.us", Subject = "grp" });
                await rig.Idle();
            }

            using var reopened = new LiteDbStore(fx.Root, Quiet);
            Assert.That(reopened.GetChat("c@s.whatsapp.net")!.UnreadCount, Is.EqualTo(4L));
            Assert.That(reopened.GetChat("c@s.whatsapp.net")!.Name, Is.EqualTo("kept"));
            Assert.That(reopened.GetMessage("A"), Is.Not.Null);
            Assert.That(reopened.GetGroup("g@g.us")!.Subject, Is.EqualTo("grp"));
            Assert.That(reopened.GetMessages("c@s.whatsapp.net"), Has.Count.EqualTo(1));
        }

        [Test]
        public async Task TwoStoresInOneProcess_DoNotInterfere()
        {
            using var a = new Rig();
            using var b = new Rig();
            a.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "only-a@s.whatsapp.net" });
            b.Ev.Emit(EmitType.Upsert, new ChatModel { ID = "only-b@s.whatsapp.net" });
            a.Ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("MA")));
            await a.Idle();
            await b.Idle();

            Assert.That(a.Store.GetChat("only-a@s.whatsapp.net"), Is.Not.Null);
            Assert.That(a.Store.GetChat("only-b@s.whatsapp.net"), Is.Null);
            Assert.That(b.Store.GetChat("only-b@s.whatsapp.net"), Is.Not.Null);
            Assert.That(b.Store.GetChat("only-a@s.whatsapp.net"), Is.Null);
            Assert.That(a.Store.GetMessage("MA"), Is.Not.Null);
            Assert.That(b.Store.GetMessage("MA"), Is.Null);
        }

        [Test]
        public void Import_Of20kMessages_CompletesQuickly_AndIsPaged()
        {
            using var fx = TestFixtures.Empty();
            using var store = new LiteDbStore(fx.Root, Quiet);
            var chats = new List<ChatModel>();
            var messages = new List<WebMessageInfo>();
            for (var c = 0; c < 20; c++)
            {
                var jid = $"{c}@s.whatsapp.net";
                chats.Add(new ChatModel { ID = jid, ConversationTimestamp = (ulong)c });
                for (var m = 0; m < 1000; m++)
                    messages.Add(Msg($"{c}-{m}", jid, (ulong)(1_700_000_000 + m)));
            }

            var batch = EventBatch.Single(BaileysEvents.MessagingHistorySet, new MessageHistoryModel(new List<ContactModel>(), chats, messages, false));
            var sw = Stopwatch.StartNew();
            store.ApplyBatch(batch);
            sw.Stop();

            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)), "20k message import");
            TestContext.Out.WriteLine($"20k import: {sw.ElapsedMilliseconds} ms");
            Assert.That(store.CountMessages("7@s.whatsapp.net"), Is.EqualTo(1000));
            var page = store.GetMessages("7@s.whatsapp.net", skip: 10, take: 25);
            Assert.That(page, Has.Count.EqualTo(25));
            Assert.That(page[0].MessageDate, Is.GreaterThan(page[24].MessageDate), "newest first");
            Assert.That(store.GetChats(0, 3).Select(x => x.ID), Is.EqualTo(new[] { "19@s.whatsapp.net", "18@s.whatsapp.net", "17@s.whatsapp.net" }));
            Assert.That(store.GetMessage("13-500"), Is.Not.Null);
        }
    }
}
