using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>
    /// Folder-based auth state compatible with Baileys <c>useMultiFileAuthState</c>:
    /// <c>creds.json</c> plus <c>{type}-{id}.json</c> key files (see <see cref="FileSignalKeyStore"/>).
    /// Opening a folder in the layout older versions of this library used converts it first (see <see cref="LegacyLayoutMigrator"/>).
    /// </summary>
    /// <remarks>
    /// Persistence of the creds is the application's job, as in Baileys: call <see cref="SaveCredsAsync"/> from the creds update event, or
    /// let <see cref="AttachTo"/> do it (single writer, coalescing, atomic).
    /// </remarks>
    public sealed class MultiFileAuthState : IAsyncDisposable
    {
        public const string CredsFileName = "creds.json";

        private readonly FileSignalKeyStore _keys;
        private readonly ILogger? _logger;
        private readonly SemaphoreSlim _credsGate = new(1, 1);
        private readonly string _credsPath;

        private readonly object _saveLock = new();
        private bool _savePending;
        private bool _saveRunning;
        private Task _saveWorker = Task.CompletedTask;
        private readonly List<Action> _detach = new();

        private MultiFileAuthState(string folder, AuthenticationCreds creds, FileSignalKeyStore keys, ILogger? logger)
        {
            Folder = folder;
            Creds = creds;
            _keys = keys;
            _logger = logger;
            _credsPath = Path.Combine(folder, CredsFileName);
            State = new AuthenticationState { Creds = creds, Keys = keys };
        }

        public string Folder { get; }
        public AuthenticationCreds Creds { get; }
        public ISignalKeyStore Keys => _keys;

        /// <summary>Creds + keys, ready for <see cref="BaileysCSharp.Core.Types.SocketConfig.Auth"/> (the socket wraps the key store itself).</summary>
        public AuthenticationState State { get; }

        /// <summary>Baileys <c>useMultiFileAuthState(folder)</c>.</summary>
        /// <exception cref="LegacyLayoutMigrationException">The folder was in the legacy layout and converting it failed (it was restored from the backup).</exception>
        public static async Task<MultiFileAuthState> OpenAsync(string folder, ILogger? logger = null, FileSignalKeyStoreOptions? options = null, CancellationToken ct = default)
        {
            if (File.Exists(folder))
                throw new InvalidOperationException($"found something that is not a directory at {folder}, either delete it or specify a different location");
            Directory.CreateDirectory(folder);

            if ((options?.MigrateLegacyLayout ?? true) && LegacyLayoutMigrator.NeedsMigration(folder))
                await Task.Run(() => LegacyLayoutMigrator.Migrate(folder, logger), ct).ConfigureAwait(false);

            var credsPath = Path.Combine(folder, CredsFileName);
            AuthenticationCreds? creds = null;
            if (File.Exists(credsPath))
            {
                try
                {
                    creds = AuthenticationCreds.Deserialize(await File.ReadAllTextAsync(credsPath, ct).ConfigureAwait(false));
                }
                catch (System.Text.Json.JsonException ex)
                {
                    // Baileys treats an unreadable creds.json as absent and re-initialises (pairing again).
                    logger?.Error(ex, $"Unreadable {CredsFileName}, starting with fresh credentials");
                }
            }

            creds ??= AuthenticationUtils.InitAuthCreds();
            return new MultiFileAuthState(folder, creds, new FileSignalKeyStore(folder, logger, options), logger);
        }

        /// <summary>Writes creds.json atomically in the Baileys shape (Baileys <c>saveCreds</c>).</summary>
        public async Task SaveCredsAsync(CancellationToken ct = default)
        {
            await _credsGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var bytes = AuthCredsSerializer.SerializeToUtf8Bytes(Creds);
                await AtomicFile.WriteAllBytesAsync(_credsPath, bytes, ct).ConfigureAwait(false);
            }
            finally { _credsGate.Release(); }
        }

        /// <summary>
        /// Handler for <c>socket.EV.Auth.Update</c>: schedules a save of the current creds. Saves are written by one background writer, a burst of
        /// updates is coalesced into one write of the latest state, and <see cref="FlushAsync"/> / disposing waits for the last write.
        /// </summary>
        public EventHandler<AuthenticationCreds> CreateCredsUpdateHandler() => (_, _) => RequestSave();

        /// <summary>Subscribes <see cref="CreateCredsUpdateHandler"/> to the emitter's creds updates; dispose the result (or this state) to unsubscribe.</summary>
        public IDisposable AttachTo(EventEmitter ev)
        {
            var handler = CreateCredsUpdateHandler();
            var subscription = ev.On(BaileysEvents.CredsUpdate, update => handler(this, update.Creds));
            Action detach = subscription.Dispose;
            lock (_detach) _detach.Add(detach);
            return new Subscription(detach);
        }

        private sealed class Subscription(Action detach) : IDisposable
        {
            private Action? _detach = detach;
            public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
        }

        private void RequestSave()
        {
            lock (_saveLock)
            {
                _savePending = true;
                if (_saveRunning) return;
                _saveRunning = true;
                _saveWorker = Task.Run(SaveLoopAsync);
            }
        }

        private async Task SaveLoopAsync()
        {
            while (true)
            {
                lock (_saveLock)
                {
                    if (!_savePending) { _saveRunning = false; return; }
                    _savePending = false;
                }

                for (var attempt = 1; ; attempt++)
                {
                    try { await SaveCredsAsync().ConfigureAwait(false); break; }
                    catch (InvalidOperationException) when (attempt < 3)
                    {
                        // the socket changed the creds while they were being serialised; take another snapshot
                        await Task.Delay(20).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger?.Error(ex, $"Could not save {CredsFileName}");
                        break;
                    }
                }
            }
        }

        /// <summary>Waits until every save requested so far has been written.</summary>
        public async Task FlushAsync()
        {
            while (true)
            {
                Task worker;
                lock (_saveLock)
                {
                    if (!_saveRunning) return;
                    worker = _saveWorker;
                }
                await worker.ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Action[] detach;
            lock (_detach) { detach = _detach.ToArray(); _detach.Clear(); }
            foreach (var d in detach) d();
            await FlushAsync().ConfigureAwait(false);
        }
    }
}
