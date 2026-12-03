using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using Proto;

namespace BaileysCSharp.Tests.Events
{
    /// <summary>
    /// EventEmitter buffer/flush semantics as they behave today (Phase 3 will redesign the emitter; keep these
    /// tests about observable delivery, not about the internals). Each test owns its emitter - parallel-safe.
    ///
    /// Current rules:
    ///  - stores created as "not bufferable" (Auth, Connection, Presence) deliver immediately;
    ///  - bufferable stores (Chats, Message, Contacts, ...) hold every emit until a Flush that actually runs;
    ///  - Flush() only runs while at least one Buffer() is outstanding, and nested Buffer() calls need matching Flush() calls
    ///    (Flush(force: true) ignores the nesting).
    /// </summary>
    public class EventEmitterTests
    {
        private static EventEmitter NewEmitter() => new(new DefaultLogger { Level = LogLevel.Fatal });

        private static WebMessageInfo Message(string id) => new() { Key = new MessageKey { Id = id, RemoteJid = "27111111111@s.whatsapp.net" } };
        private static ChatModel Chat(string id) => new() { ID = id };

        [Test]
        public void NonBufferableStores_DeliverImmediately()
        {
            using var emitter = NewEmitter();
            var creds = new List<AuthenticationCreds>();
            var states = new List<ConnectionState>();
            emitter.Auth.Update += (_, c) => creds.Add(c);
            emitter.Connection.Update += (_, s) => states.Add(s);

            var authCreds = AuthenticationUtils.InitAuthCreds();
            emitter.Emit(EmitType.Update, authCreds);
            emitter.Emit(EmitType.Update, new ConnectionState { QR = "qr-data" });

            Assert.That(creds, Is.EqualTo(new[] { authCreds }));
            Assert.That(states.Select(s => s.QR), Is.EqualTo(new[] { "qr-data" }));
        }

        [Test]
        public void NonBufferableStores_IgnoreBuffering()
        {
            using var emitter = NewEmitter();
            var calls = 0;
            emitter.Auth.Update += (_, _) => calls++;

            emitter.Buffer();
            emitter.Emit(EmitType.Update, AuthenticationUtils.InitAuthCreds());

            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void BufferedEvents_AreDeliveredOnFlush()
        {
            using var emitter = NewEmitter();
            var received = new List<string>();
            emitter.Message.Upsert += (_, e) => received.AddRange(e.Messages.Select(m => m.Key.Id));

            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Message("A")));
            emitter.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Message("B"), Message("C")));
            Assert.That(received, Is.Empty, "nothing is delivered while buffering");

            Assert.That(emitter.Flush(), Is.True);
            Assert.That(received, Is.EqualTo(new[] { "A", "B", "C" }));
        }

        [Test]
        public void ArrayStores_ReceiveTheWholeBatchInOneCall()
        {
            using var emitter = NewEmitter();
            var batches = new List<string[]>();
            emitter.Chats.Upsert += (_, chats) => batches.Add(chats.Select(c => c.ID).ToArray());

            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("1@g.us"));
            emitter.Emit(EmitType.Upsert, Chat("2@g.us"));
            emitter.Flush();

            Assert.That(batches, Has.Count.EqualTo(1));
            Assert.That(batches[0], Is.EqualTo(new[] { "1@g.us", "2@g.us" }));
        }

        [Test]
        public void FlushWithoutBuffer_DoesNothing()
        {
            using var emitter = NewEmitter();
            var calls = 0;
            emitter.Chats.Upsert += (_, _) => calls++;
            Assert.That(emitter.Flush(), Is.False);
            Assert.That(calls, Is.EqualTo(0));
        }

        [Test]
        public void BufferableEvents_EmittedWithoutBuffer_AreHeldUntilALaterFlushCycle()
        {
            // Current behaviour worth knowing about (candidate for the Phase 3 redesign): emitting on a bufferable
            // store never delivers by itself; a Flush() with no outstanding Buffer() is a no-op too.
            using var emitter = NewEmitter();
            var calls = 0;
            emitter.Chats.Upsert += (_, _) => calls++;

            emitter.Emit(EmitType.Upsert, Chat("1@g.us"));
            Assert.That(emitter.Flush(), Is.False);
            Assert.That(calls, Is.EqualTo(0));

            emitter.Buffer();
            emitter.Flush();
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void NestedBuffers_NeedMatchingFlushes()
        {
            using var emitter = NewEmitter();
            var calls = 0;
            emitter.Chats.Upsert += (_, _) => calls++;

            emitter.Buffer();
            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("1@g.us"));

            Assert.That(emitter.Flush(), Is.False, "inner flush only unwinds one level");
            Assert.That(calls, Is.EqualTo(0));
            Assert.That(emitter.Flush(), Is.True);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(emitter.buffersInProgress, Is.EqualTo(0));
        }

        [Test]
        public void ForcedFlush_IgnoresNesting()
        {
            using var emitter = NewEmitter();
            var calls = 0;
            emitter.Chats.Upsert += (_, _) => calls++;

            emitter.Buffer();
            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("1@g.us"));

            Assert.That(emitter.Flush(force: true), Is.True);
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void Flush_DeliversOnce_AndLaterCyclesOnlyDeliverNewEvents()
        {
            using var emitter = NewEmitter();
            var seen = new List<string>();
            emitter.Chats.Upsert += (_, chats) => seen.AddRange(chats.Select(c => c.ID));

            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("first"));
            emitter.Flush();

            Assert.That(emitter.Flush(), Is.False, "nothing left to flush");

            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("second"));
            emitter.Flush();

            Assert.That(seen, Is.EqualTo(new[] { "first", "second" }));
        }

        [Test]
        public void EmitTypes_AreRoutedToTheirOwnHandlers()
        {
            using var emitter = NewEmitter();
            var upserts = new List<string>();
            var updates = new List<string>();
            var deletes = new List<string>();
            emitter.Chats.Upsert += (_, c) => upserts.AddRange(c.Select(x => x.ID));
            emitter.Chats.Update += (_, c) => updates.AddRange(c.Select(x => x.ID));
            emitter.Chats.Delete += (_, c) => deletes.AddRange(c.Select(x => x.ID));

            emitter.Buffer();
            emitter.Emit(EmitType.Upsert, Chat("u"));
            emitter.Emit(EmitType.Update, Chat("p"));
            emitter.Emit(EmitType.Delete, Chat("d"));
            emitter.Flush();

            Assert.That((upserts, updates, deletes), Is.EqualTo((new List<string> { "u" }, new List<string> { "p" }, new List<string> { "d" })));
        }

        [Test]
        public void EmitWithoutSubscribers_DoesNotThrow()
        {
            using var emitter = NewEmitter();
            Assert.That(() =>
            {
                emitter.Emit(EmitType.Update, AuthenticationUtils.InitAuthCreds());
                emitter.Buffer();
                emitter.Emit(EmitType.Upsert, Chat("1@g.us"));
                emitter.Flush();
            }, Throws.Nothing);
        }

        [Test]
        public void ConcurrentEmits_AreAllDeliveredExactlyOnce()
        {
            using var emitter = NewEmitter();
            var ids = new List<string>();
            emitter.Message.Upsert += (_, e) => ids.AddRange(e.Messages.Select(m => m.Key.Id));

            emitter.Buffer();
            Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                emitter.Emit(EmitType.Upsert, new MessageEventModel(MessageEventType.Notify, Message($"m{i}"))));
            emitter.Flush();

            Assert.That(ids, Has.Count.EqualTo(2000));
            Assert.That(ids.Distinct().Count(), Is.EqualTo(2000));
        }
    }
}
