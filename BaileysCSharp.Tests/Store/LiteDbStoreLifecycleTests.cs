using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using Proto;
using BaileysLogger = BaileysCSharp.Core.Logging.ILogger;

namespace BaileysCSharp.Tests.Store
{
    /// <summary>M7 part C: the optional, decoupled LiteDB store: lifecycle, binding to a socket, upsert/delete semantics, independence from the socket.</summary>
    public class LiteDbStoreLifecycleTests
    {
        private static BaileysLogger Quiet => new DefaultLogger { Level = LogLevel.Fatal };

        private static WebMessageInfo Msg(string id, string text = "hi", string jid = "1@s.whatsapp.net") => new()
        {
            Key = new MessageKey { RemoteJid = jid, Id = id },
            Message = new Message { Conversation = text },
            MessageTimestamp = 10
        };

        [Test]
        public async Task Bind_ToASocket_PersistsItsEvents_AndGetMessageFeedsTheConfig()
        {
            using var fx = TestFixtures.Empty();
            using var store = new LiteDbStore(fx.Root, Quiet);
            var config = new SocketConfig
            {
                SessionName = "store-bind",
                CacheRoot = Path.Combine(fx.Root, "cache"),
                Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = new InMemorySignalKeyStore() },
                Logger = Quiet,
                TransportFactory = () => new BaileysCSharp.Tests.Socket.FakeTransport(),
                GetMessage = store.GetMessageAsync,
                CachedGroupMetadata = store.GetGroupMetadataAsync,
                StateReader = store,
            };
            using var socket = new WASocket(config);

            using var binding = store.Bind(socket);
            socket.EV.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("M1", "stored")));
            await socket.EV.WaitForIdleAsync();

            var found = await config.GetMessage(new MessageKey { Id = "M1", RemoteJid = "1@s.whatsapp.net" }, default);
            Assert.That(found?.Conversation, Is.EqualTo("stored"));

            // unbinding stops persistence
            binding.Dispose();
            socket.EV.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("M2")));
            await socket.EV.WaitForIdleAsync();
            Assert.That(store.GetMessage("M2"), Is.Null);
        }

        [Test]
        public async Task MessageUpsert_ReplacesAnExistingMessage()
        {
            using var fx = TestFixtures.Empty();
            using var ev = new EventEmitter(Quiet);
            using var store = new LiteDbStore(fx.Root, Quiet);
            store.Bind(ev);

            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("M1", "first")));
            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("M1", "second")));
            await ev.WaitForIdleAsync();

            Assert.That(store.CountMessages("1@s.whatsapp.net"), Is.EqualTo(1));
            Assert.That(store.GetMessage(new MessageKey { Id = "M1" })?.Conversation, Is.EqualTo("second"));
        }

        [Test]
        public void Destroy_ThenDispose_IsSafe_AndReadsReturnNull()
        {
            using var fx = TestFixtures.Empty();
            var store = new LiteDbStore(fx.Root, Quiet);

            store.Destroy();

            Assert.DoesNotThrow(() => store.Dispose());
            Assert.That(store.GetMessage("x"), Is.Null);
            Assert.That(store.GetChat("a@s.whatsapp.net"), Is.Null);
            Assert.That(store.GetContact("a@s.whatsapp.net"), Is.Null);
            Assert.That(store.GetGroup("g@g.us"), Is.Null);
            Assert.That(store.GetMessage(new MessageKey()), Is.Null);
        }

        [Test]
        public async Task DisposeAsync_ClosesTheDatabase_AndBindAfterwardsThrows()
        {
            using var fx = TestFixtures.Empty();
            using var ev = new EventEmitter(Quiet);
            var store = new LiteDbStore(fx.Root, Quiet);

            await store.DisposeAsync();

            Assert.Throws<ObjectDisposedException>(() => store.Bind(ev));
            // the file is released: it can be opened again
            using var reopened = new LiteDbStore(fx.Root, Quiet);
        }

        [Test]
        public async Task Dispose_UnsubscribesFromTheEmitter()
        {
            using var fx = TestFixtures.Empty();
            using var ev = new EventEmitter(Quiet);
            var store = new LiteDbStore(fx.Root, Quiet);
            store.Bind(ev);
            store.Dispose();

            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("M9")));
            await ev.WaitForIdleAsync();

            using var reopened = new LiteDbStore(fx.Root, Quiet);
            Assert.That(reopened.GetMessage("M9"), Is.Null);
        }

        [Test]
        public void StoreIsNotStatic_NoStaticTimerOrLock()
        {
            var statics = typeof(LiteDbStore).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Where(f => !f.IsLiteral && f.FieldType != typeof(string));
            Assert.That(statics, Is.Empty);
        }

        [Test]
        public void Collection_Upsert_UpdatesExisting_InsertBulkKeepsExisting()
        {
            using var fx = TestFixtures.Empty();
            using var db = new LiteDB.LiteDatabase(Path.Combine(fx.Root, "c.db"));
            var chats = new LiteDbCollection<ChatModel>(db);

            chats.Upsert([new ChatModel { ID = "a", Name = "old" }]);
            chats.Upsert([new ChatModel { ID = "a", Name = "new" }]);
            Assert.That(chats.FindByID("a")!.Name, Is.EqualTo("new"));

            chats.InsertBulk([new ChatModel { ID = "a", Name = "ignored" }, new ChatModel { ID = "b", Name = "b" }]);
            Assert.That(chats.FindByID("a")!.Name, Is.EqualTo("new"));
            Assert.That(chats.Count(), Is.EqualTo(2));

            chats.Add(new ChatModel { ID = "a", Name = "added" });
            Assert.That(chats.FindByID("a")!.Name, Is.EqualTo("added"));
        }
    }
}
