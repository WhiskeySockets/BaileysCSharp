using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    public sealed class TransactionOptions
    {
        /// <summary>Baileys <c>maxCommitRetries</c>.</summary>
        public int MaxCommitRetries { get; set; } = 10;
        /// <summary>Baileys <c>delayBetweenTriesMs</c>.</summary>
        public TimeSpan DelayBetweenTries { get; set; } = TimeSpan.FromSeconds(3);
    }

    /// <summary>
    /// Mirror of Baileys <c>addTransactionCapability</c>: inside <see cref="TransactionAsync{T}"/> reads are cached and
    /// writes are buffered, then committed to the inner store at the end (with retries). An exception in the work
    /// discards the buffered writes. Transactions with the same key are serialised; nested calls join the outer one.
    /// </summary>
    public sealed class TransactionalSignalKeyStore : ISignalKeyStoreWithTransaction, IListableSignalKeyStore
    {
        public bool CanListIds => _inner is IListableSignalKeyStore { CanListIds: true };

        /// <summary>Lists the committed ids of the inner store; writes buffered by a running transaction are not included.</summary>
        public IAsyncEnumerable<string> ListIdsAsync(SignalKeyType type, CancellationToken ct = default)
            => _inner is IListableSignalKeyStore listable ? listable.ListIdsAsync(type, ct) : EmptyIds();

        private static async IAsyncEnumerable<string> EmptyIds() { await Task.CompletedTask.ConfigureAwait(false); yield break; }

        private sealed class TransactionContext
        {
            public readonly object Gate = new();
            public readonly Dictionary<(SignalKeyType Type, string Id), object?> Cache = new();
            public readonly Dictionary<(SignalKeyType Type, string Id), object?> Mutations = new();
            public int DbQueries;
            public bool Closed;
        }

        private sealed class KeyedGate
        {
            public readonly SemaphoreSlim Sem = new(1, 1);
            public int Refs;
        }

        private readonly ISignalKeyStore _inner;
        private readonly ILogger _logger;
        private readonly TransactionOptions _options;
        private readonly TimeProvider _time;
        private readonly AsyncLocal<TransactionContext?> _current = new();
        private readonly Dictionary<string, KeyedGate> _txGates = new();
        private readonly Dictionary<string, SemaphoreSlim> _typeGates = new();
        private readonly PreKeyManager _preKeys;

        public TransactionalSignalKeyStore(ISignalKeyStore inner, ILogger logger, TransactionOptions? options = null, TimeProvider? timeProvider = null)
        {
            _inner = inner;
            _logger = logger;
            _options = options ?? new TransactionOptions();
            _time = timeProvider ?? TimeProvider.System;
            _preKeys = new PreKeyManager(inner, logger, TypeGate);
        }

        public bool IsInTransaction => _current.Value is { Closed: false };

        /// <summary>
        /// The ambient transaction, or null when there is none or it already completed: a task that outlived its transaction (the async
        /// context flows into detached continuations) must go straight to the store, not into a transaction that will never commit.
        /// </summary>
        private TransactionContext? OpenContext()
        {
            var ctx = _current.Value;
            if (ctx == null) return null;
            bool closed;
            lock (ctx.Gate) closed = ctx.Closed;
            if (!closed) return ctx;
            _logger.Debug("ambient transaction already completed, accessing the store directly");
            return null;
        }

        private SemaphoreSlim TypeGate(SignalKeyType type)
        {
            lock (_typeGates)
            {
                if (!_typeGates.TryGetValue(type.Name, out var gate)) _typeGates[type.Name] = gate = new SemaphoreSlim(1, 1);
                return gate;
            }
        }

        public async ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class
        {
            var ctx = OpenContext();
            if (ctx == null) return await _inner.GetAsync(type, ids, ct).ConfigureAwait(false);

            string[] missing;
            lock (ctx.Gate) missing = ids.Where(id => !ctx.Cache.ContainsKey((type, id))).Distinct().ToArray();

            if (missing.Length > 0)
            {
                lock (ctx.Gate) ctx.DbQueries++;
                _logger.Trace($"fetching {missing.Length} missing {type.Name} keys in transaction");

                IReadOnlyDictionary<string, T> fetched;
                var gate = TypeGate(type);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { fetched = await _inner.GetAsync(type, missing, ct).ConfigureAwait(false); }
                finally { gate.Release(); }

                lock (ctx.Gate)
                {
                    foreach (var id in missing)
                    {
                        // A write made by a concurrent child task while we were fetching wins over the fetched value.
                        if (ctx.Cache.ContainsKey((type, id))) continue;
                        ctx.Cache[(type, id)] = fetched.TryGetValue(id, out var v) ? v : null; // misses cached as null, like Baileys' FS store
                    }
                }
            }

            var result = new Dictionary<string, T>();
            lock (ctx.Gate)
            {
                foreach (var id in ids)
                {
                    if (ctx.Cache.TryGetValue((type, id), out var value) && value != null)
                        result[id] = type.Clone != null ? type.Clone((T)value) : (T)value;
                }
            }
            return result;
        }

        public async ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
        {
            var ctx = OpenContext();
            if (ctx == null)
            {
                await WriteDirectAsync(data, ct).ConfigureAwait(false);
                return;
            }

            foreach (var type in data.Types.ToArray())
            {
                if (ReferenceEquals(type, SignalKeyTypes.PreKey))
                {
                    await _preKeys.ProcessOperationsAsync(data, type, ctx.Gate, ctx.Cache, ctx.Mutations, true, ct).ConfigureAwait(false);
                    continue;
                }
                lock (ctx.Gate)
                {
                    foreach (var e in data.EntriesOf(type))
                    {
                        var value = e.Value == null ? null : type.CloneObject(e.Value);
                        ctx.Cache[(type, e.Id)] = value;
                        ctx.Mutations[(type, e.Id)] = value;
                    }
                }
            }
        }

        private async ValueTask WriteDirectAsync(SignalDataSet data, CancellationToken ct)
        {
            foreach (var type in data.Types)
                if (ReferenceEquals(type, SignalKeyTypes.PreKey))
                    await _preKeys.ValidateDeletionsAsync(data, type, ct).ConfigureAwait(false);

            // One queue per type; types are written in parallel.
            await Task.WhenAll(data.Types.ToArray().Select(async type =>
            {
                var gate = TypeGate(type);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try { await _inner.SetAsync(data.Slice(type), ct).ConfigureAwait(false); }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }

        public ValueTask ClearAsync(CancellationToken ct = default) => _inner.ClearAsync(ct);

        public async Task<T> TransactionAsync<T>(Func<Task<T>> work, string key, CancellationToken ct = default)
        {
            if (IsInTransaction)
            {
                _logger.Trace("reusing existing transaction context");
                return await work().ConfigureAwait(false);
            }

            var gate = await AcquireAsync(key, ct).ConfigureAwait(false);
            try
            {
                var ctx = new TransactionContext();
                _logger.Trace("entering transaction");
                try
                {
                    _current.Value = ctx;
                    T result;
                    try { result = await work().ConfigureAwait(false); }
                    finally { _current.Value = null; }

                    await CommitWithRetryAsync(ctx, ct).ConfigureAwait(false);
                    _logger.Trace($"transaction completed, dbQueries={ctx.DbQueries}");
                    return result;
                }
                catch (Exception ex)
                {
                    _logger.Warn(new { ex.Message, ex.StackTrace }, "transaction failed, rolling back");
                    throw;
                }
                finally
                {
                    lock (ctx.Gate) ctx.Closed = true;
                }
            }
            finally
            {
                Release(key, gate);
            }
        }

        private async Task CommitWithRetryAsync(TransactionContext ctx, CancellationToken ct)
        {
            SignalDataSet set;
            lock (ctx.Gate)
            {
                ctx.Closed = true; // no more writes once we commit
                if (ctx.Mutations.Count == 0) { _logger.Trace("no mutations in transaction"); return; }
                set = new SignalDataSet();
                foreach (var kv in ctx.Mutations) set.SetObject(kv.Key.Type, kv.Key.Id, kv.Value);
            }

            _logger.Trace("committing transaction");
            var attempts = Math.Max(1, _options.MaxCommitRetries);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _inner.SetAsync(set, ct).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var retriesLeft = attempts - attempt - 1;
                    _logger.Warn($"failed to commit mutations, retries left={retriesLeft}");
                    if (retriesLeft == 0) throw;
                    await Task.Delay(_options.DelayBetweenTries, _time, ct).ConfigureAwait(false);
                }
            }
        }

        private async Task<KeyedGate> AcquireAsync(string key, CancellationToken ct)
        {
            KeyedGate gate;
            lock (_txGates)
            {
                if (!_txGates.TryGetValue(key, out gate!)) _txGates[key] = gate = new KeyedGate();
                gate.Refs++;
            }
            try
            {
                await gate.Sem.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                Unref(key, gate);
                throw;
            }
            return gate;
        }

        private void Release(string key, KeyedGate gate)
        {
            gate.Sem.Release();
            Unref(key, gate);
        }

        private void Unref(string key, KeyedGate gate)
        {
            lock (_txGates)
            {
                if (--gate.Refs == 0) _txGates.Remove(key);
            }
        }
    }

    /// <summary>
    /// Mirror of Baileys <c>PreKeyManager</c>. libsignal removes a pre-key on every pkmsg decrypt, including duplicates,
    /// so deletions are only accepted for keys that actually exist (in the transaction cache, or in the store outside a
    /// transaction); other deletions are dropped with a warning.
    /// </summary>
    internal sealed class PreKeyManager
    {
        private readonly ISignalKeyStore _store;
        private readonly ILogger _logger;
        private readonly Func<SignalKeyType, SemaphoreSlim> _gateFor;

        public PreKeyManager(ISignalKeyStore store, ILogger logger, Func<SignalKeyType, SemaphoreSlim> gateFor)
        {
            _store = store;
            _logger = logger;
            _gateFor = gateFor;
        }

        public async Task ProcessOperationsAsync(SignalDataSet data, SignalKeyType type, object gateObj,
            Dictionary<(SignalKeyType Type, string Id), object?> cache,
            Dictionary<(SignalKeyType Type, string Id), object?> mutations,
            bool isInTransaction, CancellationToken ct)
        {
            var entries = data.EntriesOf(type).ToList();
            if (entries.Count == 0) return;

            var gate = _gateFor(type);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var deletions = new List<string>();
                lock (gateObj)
                {
                    foreach (var e in entries)
                    {
                        if (e.Value == null) { deletions.Add(e.Id); continue; }
                        var value = type.CloneObject(e.Value);
                        cache[(type, e.Id)] = value;
                        mutations[(type, e.Id)] = value;
                    }
                }
                if (deletions.Count == 0) return;

                if (isInTransaction)
                {
                    lock (gateObj)
                    {
                        foreach (var id in deletions)
                        {
                            if (cache.TryGetValue((type, id), out var existing) && existing != null)
                            {
                                cache[(type, id)] = null;
                                mutations[(type, id)] = null;
                            }
                            else _logger.Warn($"Skipping deletion of non-existent {type.Name} in transaction: {id}");
                        }
                    }
                }
                else
                {
                    var existing = await ExistingIdsAsync(type, deletions, ct).ConfigureAwait(false);
                    lock (gateObj)
                    {
                        foreach (var id in deletions)
                        {
                            if (existing.Contains(id)) { cache[(type, id)] = null; mutations[(type, id)] = null; }
                            else _logger.Warn($"Skipping deletion of non-existent {type.Name}: {id}");
                        }
                    }
                }
            }
            finally { gate.Release(); }
        }

        /// <summary>Removes deletions of keys that do not exist in the store from <paramref name="data"/>.</summary>
        public async Task ValidateDeletionsAsync(SignalDataSet data, SignalKeyType type, CancellationToken ct)
        {
            var deletionIds = data.EntriesOf(type).Where(e => e.Value == null).Select(e => e.Id).ToList();
            if (deletionIds.Count == 0) return;

            var gate = _gateFor(type);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var existing = await ExistingIdsAsync(type, deletionIds, ct).ConfigureAwait(false);
                foreach (var id in deletionIds)
                {
                    if (existing.Contains(id)) continue;
                    _logger.Warn($"Skipping deletion of non-existent {type.Name}: {id}");
                    data.Remove(type, id);
                }
            }
            finally { gate.Release(); }
        }

        private async Task<HashSet<string>> ExistingIdsAsync(SignalKeyType type, List<string> ids, CancellationToken ct)
        {
            if (type != SignalKeyTypes.PreKey) throw new NotSupportedException($"PreKeyManager only handles {SignalKeyTypes.PreKey.Name}.");
            var found = await _store.GetAsync(SignalKeyTypes.PreKey, ids, ct).ConfigureAwait(false);
            return found.Keys.ToHashSet();
        }
    }
}
