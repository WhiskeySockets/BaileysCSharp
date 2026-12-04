using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using Microsoft.Extensions.Time.Testing;
using Proto;
using System.Collections.Concurrent;
using static Proto.Message.Types.HistorySyncNotification.Types;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Baileys' sync state machine (chats.ts) over the real emitter and a fake clock.</summary>
    public class SyncStateMachineTests
    {
        private sealed class Rig : IDisposable
        {
            public FakeTimeProvider Time { get; } = new();
            public EventEmitter Ev { get; }
            public AuthenticationCreds Creds { get; } = AuthenticationUtils.InitAuthCreds();
            public SyncStateMachine Sm { get; }
            public int Resyncs;
            public ConcurrentQueue<EventBatch> Batches { get; } = new();
            private readonly List<IDisposable> subs = new();

            public Rig(int accountSyncCounter = 0, bool shouldSyncHistory = true)
            {
                var logger = new DefaultLogger { Level = LogLevel.Fatal };
                Ev = new EventEmitter(logger, Time);
                Creds.AccountSyncCounter = accountSyncCounter;
                Sm = new SyncStateMachine(Ev, () => Creds, Time, logger, _ => shouldSyncHistory,
                    () =>
                    {
                        Interlocked.Increment(ref Resyncs);
                        return Task.CompletedTask;
                    },
                    (ex, id) => throw new AssertionException($"unexpected error in {id}: {ex}"));
                subs.Add(Ev.OnSync(BaileysEvents.ConnectionUpdate, Sm.HandleConnectionUpdate));
                subs.Add(Ev.Process(b => Batches.Enqueue(b)));
            }

            /// <summary>The login buffer of BaseSocket.BeforeConnect and the `ib offline` flush, then receivedPendingNotifications.</summary>
            public void ReceivePendingNotifications(bool loginBuffer = true)
            {
                if (loginBuffer)
                {
                    Ev.Buffer();
                    Ev.Emit(BaileysEvents.ChatsUpsert, (IReadOnlyList<ChatModel>)new[] { new ChatModel { ID = "login@s.whatsapp.net" } });
                    Ev.Flush();
                }
                Ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { ReceivedPendingNotifications = true });
            }

            public void EmitChat(string id) =>
                Ev.Emit(BaileysEvents.ChatsUpsert, (IReadOnlyList<ChatModel>)new[] { new ChatModel { ID = id } });

            public async Task<string[]> Delivered()
            {
                await Ev.WaitForIdleAsync();
                return Batches.SelectMany(b => b.ChatsUpsert ?? []).Select(c => c.ID).ToArray();
            }

            public async Task<MessagingHistoryStatus[]> Statuses()
            {
                await Ev.WaitForIdleAsync();
                return Batches.Select(b => b.Get(BaileysEvents.MessagingHistoryStatus)).Where(x => x != null).Select(x => x!).ToArray();
            }

            public void Dispose()
            {
                foreach (var s in subs) s.Dispose();
                Sm.Dispose();
                Ev.Dispose();
            }
        }

        private static Message.Types.HistorySyncNotification Notification(HistorySyncType type, uint progress = 0) => new() { SyncType = type, Progress = progress };

        [Test]
        public async Task ReconnectWithAccountSyncCounter_GoesOnlineImmediately_AndFlushes()
        {
            using var rig = new Rig(accountSyncCounter: 2);
            rig.Ev.Buffer(); // login buffer
            rig.EmitChat("held@s.whatsapp.net");
            Assert.That(await rig.Delivered(), Is.Empty, "held by the buffer");

            // `ib offline`: flush the login buffer, then receivedPendingNotifications
            rig.Ev.Flush();
            rig.Ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { ReceivedPendingNotifications = true });

            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(await rig.Delivered(), Is.EqualTo(new[] { "held@s.whatsapp.net" }));
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(2), "unchanged on reconnect");
        }

        [Test]
        public async Task HistorySyncDisabledByConfig_GoesOnline_AndFlushes()
        {
            using var rig = new Rig(shouldSyncHistory: false);
            rig.ReceivePendingNotifications();
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(0));
            await rig.Delivered();
        }

        [Test]
        public async Task FreshLogin_TimesOutAfter20s_GoesOnline_FlushesAndBumpsCounter()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.AwaitingInitialSync));
            Assert.That(rig.Ev.IsBuffering, Is.True);

            rig.EmitChat("buffered@s.whatsapp.net");
            rig.Time.Advance(TimeSpan.FromSeconds(19));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.AwaitingInitialSync));
            Assert.That(await rig.Delivered(), Does.Not.Contain("buffered@s.whatsapp.net"));

            rig.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(1));
            Assert.That(await rig.Delivered(), Does.Contain("buffered@s.whatsapp.net"));
            await rig.Ev.WaitForIdleAsync();
            Assert.That(rig.Batches.Any(b => b.CredsUpdate != null), Is.True, "creds.update emitted for the counter");
        }

        [Test]
        public async Task HistoryNotification_Syncing_ThenAppStateSync_GoesOnline_Flushes_AndBumpsCounter()
        {
            using var rig = new Rig();
            rig.Creds.MyAppStateKeyId = "key";
            rig.ReceivePendingNotifications();
            rig.EmitChat("buffered@s.whatsapp.net");

            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.InitialBootstrap), shouldProcess: true);
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Syncing));
            Assert.That(rig.Ev.IsBuffering, Is.True, "buffering continues while syncing");

            rig.Time.Advance(TimeSpan.FromSeconds(25));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Syncing), "the 20 s timeout was cancelled by the notification");
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(0));

            await rig.Sm.DoAppStateSync();
            Assert.That(rig.Resyncs, Is.EqualTo(1));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(1));
            Assert.That(await rig.Delivered(), Does.Contain("buffered@s.whatsapp.net"));

            // Online: a late notification does not sync again
            await rig.Sm.DoAppStateSync();
            Assert.That(rig.Resyncs, Is.EqualTo(1));
        }

        [Test]
        public async Task HistoryNotification_NotProcessable_GoesOnline_AndFlushes()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            rig.EmitChat("buffered@s.whatsapp.net");
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.OnDemand), shouldProcess: false);

            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(await rig.Delivered(), Does.Contain("buffered@s.whatsapp.net"));
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(0), "the counter is only bumped by a completed sync or the timeout");
        }

        [Test]
        public async Task MissingAppStateKey_StaysSyncing_UntilKeyShare_ThenSyncs()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.InitialBootstrap), true);

            await rig.Sm.DoAppStateSync();
            Assert.That(rig.Resyncs, Is.EqualTo(0));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Syncing));

            await rig.Sm.OnAppStateSyncKeyShare();
            Assert.That(rig.Resyncs, Is.EqualTo(0), "key still missing");

            rig.Creds.MyAppStateKeyId = "late-key";
            await rig.Sm.OnAppStateSyncKeyShare();
            Assert.That(rig.Resyncs, Is.EqualTo(1));
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            Assert.That(rig.Ev.IsBuffering, Is.False);
        }

        [Test]
        public async Task BufferNeverStaysHeld_SafetyFlushReleasesAStuckSync()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.InitialBootstrap), true);
            rig.EmitChat("stuck@s.whatsapp.net");
            Assert.That(rig.Ev.IsBuffering, Is.True);

            // no key ever arrives: Syncing never completes, the emitter's 30 s backstop releases the buffer
            rig.Time.Advance(TimeSpan.FromSeconds(31));
            Assert.That(rig.Ev.IsBuffering, Is.False);
            Assert.That(await rig.Delivered(), Does.Contain("stuck@s.whatsapp.net"));
        }

        [Test]
        public async Task Close_ResetsToConnecting_AndCancelsTimers()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.AwaitingInitialSync));

            rig.Ev.Flush(); // what EndAsync does before the close update
            rig.Ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { Connection = WAConnectionState.Close });
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Connecting));

            rig.Time.Advance(TimeSpan.FromSeconds(60));
            Assert.That(rig.Creds.AccountSyncCounter, Is.EqualTo(0), "the 20 s timeout did not fire after the reset");
            await rig.Ev.WaitForIdleAsync();
        }

        [Test]
        public async Task PendingNotificationsOnlyActOnceWhileConnecting()
        {
            using var rig = new Rig(accountSyncCounter: 1);
            rig.ReceivePendingNotifications();
            Assert.That(rig.Sm.Phase, Is.EqualTo(SyncPhase.Online));
            rig.Ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate { ReceivedPendingNotifications = true });
            Assert.That(rig.Ev.IsBuffering, Is.False, "a second notification while Online does not buffer again");
            await rig.Ev.WaitForIdleAsync();
        }

        [Test]
        public async Task HistoryStatus_Complete_ForBootstrapAndRecent100_PausedAfter120s()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();

            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.InitialBootstrap), true);
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.InitialBootstrap), true);
            var statuses = await rig.Statuses();
            Assert.That(statuses, Has.Length.EqualTo(1), "bootstrap completes once");
            Assert.That(statuses[0].Status, Is.EqualTo(MessagingHistoryStatusKind.Complete));
            Assert.That(statuses[0].Explicit, Is.True);

            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.Recent, 40), true);
            rig.Time.Advance(TimeSpan.FromSeconds(119));
            Assert.That(await rig.Statuses(), Has.Length.EqualTo(1));
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            statuses = await rig.Statuses();
            Assert.That(statuses, Has.Length.EqualTo(2));
            Assert.That(statuses[1].Status, Is.EqualTo(MessagingHistoryStatusKind.Paused));
            Assert.That(statuses[1].Explicit, Is.False);
        }

        [Test]
        public async Task HistoryStatus_RecentAt100_IsCompleteAndCancelsPausedTimer()
        {
            using var rig = new Rig();
            rig.ReceivePendingNotifications();
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.Recent, 50), true);
            rig.Sm.OnHistoryNotification(Notification(HistorySyncType.Recent, 100), true);
            rig.Time.Advance(TimeSpan.FromSeconds(300));

            var statuses = await rig.Statuses();
            Assert.That(statuses, Has.Length.EqualTo(1));
            Assert.That(statuses[0].Status, Is.EqualTo(MessagingHistoryStatusKind.Complete));
        }
    }
}
