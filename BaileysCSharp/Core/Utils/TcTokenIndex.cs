using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// The persisted <c>__index</c> of tctoken storage ids (Baileys <c>tcTokenKnownJids</c> + <c>trackTcTokenJid</c> + <c>pruneExpiredTcTokens</c>):
    /// an in-memory set seeded from the store, saved (merged with what is persisted) 5 seconds after the last new id, and used to prune
    /// expired tokens.
    /// </summary>
    public sealed class TcTokenIndex : IDisposable
    {
        public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(24);

        private readonly ISignalKeyStore _keys;
        private readonly ILogger? _logger;
        private readonly TimeProvider _time;
        private readonly HashSet<string> _known = new(StringComparer.Ordinal);
        private readonly object _lock = new();
        private readonly Lazy<Task> _loaded;
        private ITimer? _timer;
        private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
        private bool _disposed;

        public TcTokenIndex(ISignalKeyStore keys, ILogger? logger = null, TimeProvider? timeProvider = null)
        {
            _keys = keys;
            _logger = logger;
            _time = timeProvider ?? TimeProvider.System;
            _loaded = new Lazy<Task>(LoadAsync);
        }

        /// <summary>The ids currently tracked in memory.</summary>
        public IReadOnlyCollection<string> Known { get { lock (_lock) return _known.ToList(); } }

        private async Task LoadAsync()
        {
            try
            {
                var jids = await TcTokenUtils.ReadIndexAsync(_keys).ConfigureAwait(false);
                lock (_lock) foreach (var jid in jids) _known.Add(jid);
                _logger?.Debug(new { count = jids.Count }, "loaded tctoken index");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.Warn(new { ex.Message }, "failed to load tctoken index");
            }
        }

        /// <summary>Loads the persisted index once (idempotent).</summary>
        public Task EnsureLoadedAsync() => _loaded.Value;

        /// <summary>Baileys <c>trackTcTokenJid</c>: remembers a storage id and schedules the (debounced) save.</summary>
        public void Track(string jid)
        {
            if (string.IsNullOrEmpty(jid) || jid == TcTokenUtils.IndexKey) return;

            lock (_lock)
            {
                if (_disposed || !_known.Add(jid)) return;
                _timer?.Dispose();
                _timer = DetachedTask.CreateTimer(_time, _ => _ = SaveSafeAsync(), SaveDelay);
            }
        }

        private async Task SaveSafeAsync()
        {
            try { await FlushAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger?.Warn(new { ex.Message }, "failed to save tctoken index"); }
        }

        /// <summary>Baileys <c>flushTcTokenIndex</c>: writes the persisted index merged with the tracked ids.</summary>
        public async Task FlushAsync()
        {
            lock (_lock)
            {
                _timer?.Dispose();
                _timer = null;
            }

            var set = new SignalDataSet();
            await TcTokenUtils.AddMergedIndexAsync(_keys, set, Known).ConfigureAwait(false);
            await _keys.SetAsync(set).ConfigureAwait(false);
        }

        /// <summary>Cancels a pending save (the connection closed).</summary>
        public void CancelPendingSave()
        {
            lock (_lock)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }

        /// <summary>Baileys <c>lastTcTokenPruneTs</c> throttle: true at most once per 24 hours (marks the run as started).</summary>
        public bool TryBeginPrune()
        {
            var now = _time.GetUtcNow();
            lock (_lock)
            {
                if (now - _lastPrune < PruneInterval) return false;
                _lastPrune = now;
                return true;
            }
        }

        /// <summary>
        /// Baileys <c>pruneExpiredTcTokens</c>: drops tokens (and our issuance timestamps) older than the 4 bucket window, keeps what is
        /// still valid and rewrites the index with the survivors.
        /// </summary>
        public async Task PruneExpiredAsync()
        {
            try
            {
                await EnsureLoadedAsync().ConfigureAwait(false);

                // union with the persisted index picks up ids added by other layers
                var all = new HashSet<string>(Known, StringComparer.Ordinal);
                foreach (var jid in await TcTokenUtils.ReadIndexAsync(_keys).ConfigureAwait(false)) all.Add(jid);
                if (all.Count == 0) return;

                var tokens = await _keys.GetAsync(SignalKeyTypes.TcToken, all.ToList()).ConfigureAwait(false);
                var writes = new SignalDataSet();
                var survivors = new List<string>();
                var mutated = 0;

                foreach (var jid in all)
                {
                    if (!tokens.TryGetValue(jid, out var entry))
                    {
                        mutated++; // tracked but nothing in the store: drop from the index
                        continue;
                    }

                    var hasPeerToken = entry.Token.Length > 0;
                    var peerTokenExpired = hasPeerToken && TcTokenUtils.IsTcTokenExpired(entry.Timestamp, _time);
                    var hasSenderTs = entry.SenderTimestamp != null;
                    var senderTsExpired = hasSenderTs && TcTokenUtils.IsTcTokenExpired(entry.SenderTimestamp, _time);
                    var keepPeerToken = hasPeerToken && !peerTokenExpired;
                    var keepSenderTs = hasSenderTs && !senderTsExpired;

                    if (!keepPeerToken && !keepSenderTs)
                    {
                        writes.Set(SignalKeyTypes.TcToken, jid, null);
                        mutated++;
                    }
                    else if (peerTokenExpired && keepSenderTs)
                    {
                        writes.Set(SignalKeyTypes.TcToken, jid, new TcTokenEntry { Token = [], SenderTimestamp = entry.SenderTimestamp });
                        survivors.Add(jid);
                        mutated++;
                    }
                    else
                    {
                        survivors.Add(jid);
                    }
                }

                if (mutated == 0) return;

                writes.Set(SignalKeyTypes.TcToken, TcTokenUtils.IndexKey,
                    new TcTokenEntry { Token = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(survivors)) });
                await _keys.SetAsync(writes).ConfigureAwait(false);

                lock (_lock)
                {
                    _known.Clear();
                    foreach (var jid in survivors) _known.Add(jid);
                }

                _logger?.Debug(new { mutated, remaining = survivors.Count }, "pruned expired tctokens");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.Warn(new { ex.Message }, "failed to prune expired tctokens");
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                _timer?.Dispose();
                _timer = null;
            }
        }
    }
}
