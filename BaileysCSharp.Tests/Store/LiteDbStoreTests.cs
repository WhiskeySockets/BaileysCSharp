using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types.Messages;
using Proto;

namespace BaileysCSharp.Tests.Store
{
    public class LiteDbStoreTests
    {
        private static WebMessageInfo Msg(string id) => new()
        {
            Key = new MessageKey { RemoteJid = "1@s.whatsapp.net", Id = id, FromMe = false },
            Message = new Message { Conversation = "hi " + id },
            MessageTimestamp = 1
        };

        [Test]
        public async Task Upserts_ReplaceAndSurviveReopen()
        {
            using var fx = TestFixtures.Empty();
            var ev = new EventEmitter(new DefaultLogger { Level = LogLevel.Fatal });
            var store = new LiteDbStore(fx.Root, new DefaultLogger { Level = LogLevel.Fatal });
            store.Bind(ev);
            ev.Buffer();

            ev.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Msg("A"), Msg("B")));
            ev.Flush();
            await ev.WaitForIdleAsync();
            ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g@g.us", Subject = "one" });
            ev.Flush();
            await ev.WaitForIdleAsync();
            ev.Emit(EmitType.Upsert, new GroupMetadataModel { ID = "g@g.us", Subject = "two" });
            ev.Flush();
            await ev.WaitForIdleAsync();

            Assert.That(await store.GetMessageAsync(new MessageKey { Id = "A" }), Is.Not.Null);
            Assert.That((await store.GetGroupMetadataAsync("g@g.us"))!.Subject, Is.EqualTo("two"), "upsert replaces");

            store.Dispose();
            using var reopened = new LiteDbStore(fx.Root, new DefaultLogger { Level = LogLevel.Fatal });
            Assert.That(await reopened.GetMessageAsync(new MessageKey { Id = "B" }), Is.Not.Null);
            Assert.That(reopened.GetMessage("A"), Is.Not.Null);
        }
    }

    public class MultiFileAuthStateSaveTests
    {
        [Test]
        public async Task AttachTo_SavesCredsOnUpdate_AndFlushOnDispose()
        {
            using var fx = TestFixtures.Empty();
            var ev = new EventEmitter(new DefaultLogger { Level = LogLevel.Fatal });
            var state = await MultiFileAuthState.OpenAsync(fx.Root);
            using var sub = state.AttachTo(ev);

            state.Creds.Platform = "marker-platform";
            ev.Emit(EmitType.Update, state.Creds);
            await ev.WaitForIdleAsync();
            await state.DisposeAsync();

            Assert.That(File.ReadAllText(fx.PathTo("creds.json")), Does.Contain("marker-platform"));
        }
    }
}
