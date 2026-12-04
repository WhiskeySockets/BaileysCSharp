using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.WABinary;
using Proto;

namespace BaileysCSharp.Core.Socket
{
    /// <summary>Baileys <c>SyncState</c> (<c>Types/State.ts</c>).</summary>
    internal enum SyncPhase
    {
        /// <summary>Connecting, pending notifications not received yet.</summary>
        Connecting,
        /// <summary>Pending notifications received; events are buffered until we know whether a history sync follows.</summary>
        AwaitingInitialSync,
        /// <summary>Initial app state sync in progress; buffering continues.</summary>
        Syncing,
        /// <summary>Initial sync done or skipped; events flow in real time.</summary>
        Online,
    }

    /// <summary>
    /// Port of the sync state machine of Baileys <c>Socket/chats.ts</c> (<c>syncState</c>, <c>awaitingSyncTimeout</c>, the history status tracking
    /// in <c>upsertMessage</c> and the <c>connection.update</c> handler). It owns the buffer started when the pending notifications arrive and
    /// releases it when the socket goes <see cref="SyncPhase.Online"/>; the emitter's 30 s safety flush stays as the backstop.
    /// </summary>
    internal sealed class SyncStateMachine : IDisposable
    {
        internal static readonly TimeSpan AwaitingSyncTimeout = TimeSpan.FromSeconds(20);
        internal static readonly TimeSpan HistorySyncPausedTimeout = TimeSpan.FromSeconds(120);

        private readonly object gate = new();
        private readonly EventEmitter ev;
        private readonly Func<AuthenticationCreds?> getCreds;
        private readonly TimeProvider time;
        private readonly ILogger logger;
        private readonly Func<Message.Types.HistorySyncNotification, bool> shouldSyncHistory;
        private readonly Func<Task> resyncAllAppState;
        private readonly Action<Exception, string> onUnexpectedError;

        private SyncPhase phase = SyncPhase.Connecting;
        private ITimer? awaitingTimer;
        private ITimer? pausedTimer;
        private bool initialBootstrapComplete;
        private bool recentSyncComplete;
        private bool disposed;

        public SyncStateMachine(
            EventEmitter ev,
            Func<AuthenticationCreds?> getCreds,
            TimeProvider time,
            ILogger logger,
            Func<Message.Types.HistorySyncNotification, bool> shouldSyncHistory,
            Func<Task> resyncAllAppState,
            Action<Exception, string> onUnexpectedError)
        {
            this.ev = ev;
            this.getCreds = getCreds;
            this.time = time;
            this.logger = logger;
            this.shouldSyncHistory = shouldSyncHistory;
            this.resyncAllAppState = resyncAllAppState;
            this.onUnexpectedError = onUnexpectedError;
        }

        public SyncPhase Phase
        {
            get { lock (gate) { return phase; } }
        }

        /// <summary>
        /// Baileys <c>ev.on('connection.update')</c> of <c>chats.ts</c> (state part). Call it synchronously from the emitter so buffering starts
        /// before the next event is emitted.
        /// </summary>
        public void HandleConnectionUpdate(ConnectionUpdate e)
        {
            if (e.Connection == WAConnectionState.Close)
            {
                // blocked collections / paused timer are cleared on close
                CancelPausedTimer();
                Reset();
                return;
            }

            if (e.ReceivedPendingNotifications != true)
                return;

            lock (gate)
            {
                if (disposed || phase != SyncPhase.Connecting)
                    return;

                initialBootstrapComplete = false;
                recentSyncComplete = false;
                CancelPausedTimerLocked();
                phase = SyncPhase.AwaitingInitialSync;
            }

            logger.Info("Connection is now AwaitingInitialSync, buffering events");
            ev.Buffer();

            var willSyncHistory = shouldSyncHistory(new Message.Types.HistorySyncNotification
            {
                SyncType = Message.Types.HistorySyncNotification.Types.HistorySyncType.Recent
            });
            if (!willSyncHistory)
            {
                logger.Info("History sync is disabled by config, not waiting for notification. Transitioning to Online.");
                GoOnlineAndFlush(SyncPhase.AwaitingInitialSync);
                return;
            }

            // on reconnection the server does not push history sync notifications: the device already has its data
            if ((getCreds()?.AccountSyncCounter ?? 0) > 0)
            {
                logger.Info("Reconnection with existing sync data, skipping history sync wait. Transitioning to Online.");
                GoOnlineAndFlush(SyncPhase.AwaitingInitialSync);
                return;
            }

            logger.Info("First connection, awaiting history sync notification with a 20s timeout.");
            lock (gate)
            {
                if (disposed || phase != SyncPhase.AwaitingInitialSync)
                    return;
                awaitingTimer?.Dispose();
                awaitingTimer = time.CreateTimer(_ => OnAwaitingTimeout(), null, AwaitingSyncTimeout, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnAwaitingTimeout()
        {
            try
            {
                lock (gate)
                {
                    if (disposed || phase != SyncPhase.AwaitingInitialSync)
                        return;
                    phase = SyncPhase.Online;
                    awaitingTimer?.Dispose();
                    awaitingTimer = null;
                }

                logger.Warn("Timeout in AwaitingInitialSync, forcing state to Online and flushing buffer");
                ev.Flush();

                // increment so subsequent reconnections skip the 20s wait; late history is still processed by processMessage
                BumpAccountSyncCounter();
            }
            catch (Exception ex)
            {
                onUnexpectedError(ex, "sync state timeout");
            }
        }

        private void GoOnlineAndFlush(SyncPhase expected)
        {
            lock (gate)
            {
                if (disposed || phase != expected)
                    return;
                phase = SyncPhase.Online;
            }
            ev.Flush();
        }

        private void BumpAccountSyncCounter()
        {
            var creds = getCreds();
            if (creds == null)
                return;
            creds.AccountSyncCounter++;
            ev.Emit(BaileysEvents.CredsUpdate, new CredsUpdate(creds));
        }

        /// <summary>
        /// The history part of Baileys <c>upsertMessage</c>: the <c>messaging-history.status</c> events and the decision whether to sync
        /// (<see cref="SyncPhase.Syncing"/>) or go online. <paramref name="shouldProcess"/> is <c>shouldSyncHistoryMessage &amp;&amp; processable type</c>.
        /// </summary>
        public void OnHistoryNotification(Message.Types.HistorySyncNotification? historyMsg, bool shouldProcess)
        {
            if (historyMsg == null)
                return;

            if (shouldProcess)
                TrackHistoryStatus(historyMsg);

            var flush = false;
            lock (gate)
            {
                if (disposed || phase != SyncPhase.AwaitingInitialSync)
                    return;

                awaitingTimer?.Dispose();
                awaitingTimer = null;

                if (shouldProcess)
                {
                    phase = SyncPhase.Syncing;
                    logger.Info("Transitioned to Syncing state");
                    // DoAppStateSync does the final flush
                }
                else
                {
                    phase = SyncPhase.Online;
                    flush = true;
                    logger.Info("History sync skipped, transitioning to Online state and flushing buffer");
                }
            }

            if (flush)
                ev.Flush();
        }

        private void TrackHistoryStatus(Message.Types.HistorySyncNotification historyMsg)
        {
            var syncType = historyMsg.SyncType;
            var statusType = (HistorySync.Types.HistorySyncType)(int)syncType;
            var emitComplete = false;

            lock (gate)
            {
                if (disposed)
                    return;

                // INITIAL_BOOTSTRAP: fire immediately, no progress check
                if (syncType == Message.Types.HistorySyncNotification.Types.HistorySyncType.InitialBootstrap && !initialBootstrapComplete)
                {
                    initialBootstrapComplete = true;
                    emitComplete = true;
                }

                // RECENT with progress 100: explicit completion
                if (syncType == Message.Types.HistorySyncNotification.Types.HistorySyncType.Recent && historyMsg.Progress == 100 && !recentSyncComplete)
                {
                    recentSyncComplete = true;
                    CancelPausedTimerLocked();
                    emitComplete = true;
                }

                // any RECENT chunk (re)arms the paused timeout
                if (syncType == Message.Types.HistorySyncNotification.Types.HistorySyncType.Recent && !recentSyncComplete)
                {
                    CancelPausedTimerLocked();
                    pausedTimer = time.CreateTimer(_ => OnHistoryPaused(), null, HistorySyncPausedTimeout, Timeout.InfiniteTimeSpan);
                }
            }

            if (emitComplete)
                ev.Emit(BaileysEvents.MessagingHistoryStatus, new MessagingHistoryStatus(statusType, MessagingHistoryStatusKind.Complete, true));
        }

        private void OnHistoryPaused()
        {
            try
            {
                lock (gate)
                {
                    if (disposed || recentSyncComplete)
                        return;
                    recentSyncComplete = true;
                    pausedTimer?.Dispose();
                    pausedTimer = null;
                }

                ev.Emit(BaileysEvents.MessagingHistoryStatus, new MessagingHistoryStatus(HistorySync.Types.HistorySyncType.Recent, MessagingHistoryStatusKind.Paused, false));
            }
            catch (Exception ex)
            {
                onUnexpectedError(ex, "history sync paused timeout");
            }
        }

        /// <summary>
        /// Baileys <c>doAppStateSync</c>: only in <see cref="SyncPhase.Syncing"/>. Resyncs all collections, then goes online, flushes and
        /// bumps <c>accountSyncCounter</c>. Without an app state key the sync is not attempted (the C# app state sync has no
        /// "blocked collections" yet): the machine stays in Syncing until <see cref="OnAppStateSyncKeyShare"/> brings the key.
        /// </summary>
        public async Task DoAppStateSync()
        {
            if (Phase != SyncPhase.Syncing)
                return;

            if (getCreds()?.MyAppStateKeyId == null)
            {
                logger.Warn("skipping app state sync, as myAppStateKeyId is not set");
                return;
            }

            logger.Info("Doing app state sync");
            await resyncAllAppState().ConfigureAwait(false);

            lock (gate)
            {
                if (disposed || phase != SyncPhase.Syncing)
                    return; // another caller finished the sync (or the socket closed) meanwhile
                phase = SyncPhase.Online;
            }

            logger.Info("App state sync complete, transitioning to Online state and flushing buffer");
            ev.Flush();
            BumpAccountSyncCounter();
        }

        /// <summary>If the app state key arrives while waiting to sync, trigger the sync now.</summary>
        public async Task OnAppStateSyncKeyShare()
        {
            if (Phase != SyncPhase.Syncing)
                return;
            logger.Info("App state sync key arrived, triggering app state sync");
            await DoAppStateSync().ConfigureAwait(false);
        }

        /// <summary>Back to <see cref="SyncPhase.Connecting"/> (Baileys end handler).</summary>
        public void Reset()
        {
            lock (gate)
            {
                awaitingTimer?.Dispose();
                awaitingTimer = null;
                phase = SyncPhase.Connecting;
            }
        }

        private void CancelPausedTimer()
        {
            lock (gate) { CancelPausedTimerLocked(); }
        }

        private void CancelPausedTimerLocked()
        {
            pausedTimer?.Dispose();
            pausedTimer = null;
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                awaitingTimer?.Dispose();
                awaitingTimer = null;
                CancelPausedTimerLocked();
            }
        }
    }
}
