using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>Pluggable cache behind <see cref="CacheableSignalKeyStore"/> (Baileys <c>CacheStore</c>).</summary>
    public interface ISignalCache
    {
        bool TryGet(string key, out object? value);
        void Set(string key, object? value);
        void Remove(string key);
        void Clear();
    }

    /// <summary>
    /// Default in-process cache: absolute expiry from the time of <c>Set</c> (Baileys <c>stdTTL</c>), optional entry-count
    /// limit, time from a <see cref="TimeProvider"/> so TTLs are testable.
    /// </summary>
    public sealed class TtlSignalCache : ISignalCache
    {
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5); // DEFAULT_CACHE_TTLS.SIGNAL_STORE

        private readonly record struct Entry(object? Value, DateTimeOffset Expires);

        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly object _lock = new();
        private readonly TimeSpan _ttl;
        private readonly int? _sizeLimit;
        private readonly TimeProvider _time;
        private DateTimeOffset _nextSweep;

        public TtlSignalCache(TimeSpan? ttl = null, int? sizeLimit = null, TimeProvider? timeProvider = null)
        {
            _ttl = ttl ?? DefaultTtl;
            _sizeLimit = sizeLimit;
            _time = timeProvider ?? TimeProvider.System;
            _nextSweep = _time.GetUtcNow() + _ttl;
        }

        public int Count { get { lock (_lock) return _entries.Count; } }

        public bool TryGet(string key, out object? value)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(key, out var e))
                {
                    if (e.Expires > _time.GetUtcNow()) { value = e.Value; return true; }
                    _entries.Remove(key);
                }
            }
            value = null;
            return false;
        }

        public void Set(string key, object? value)
        {
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                _entries[key] = new Entry(value, now + _ttl);
                if (now >= _nextSweep) Sweep(now);
                if (_sizeLimit is int limit && _entries.Count > limit) Evict(now, limit);
            }
        }

        public void Remove(string key) { lock (_lock) _entries.Remove(key); }

        public void Clear() { lock (_lock) _entries.Clear(); }

        private void Sweep(DateTimeOffset now)
        {
            foreach (var key in _entries.Where(kv => kv.Value.Expires <= now).Select(kv => kv.Key).ToList())
                _entries.Remove(key);
            _nextSweep = now + _ttl;
        }

        private void Evict(DateTimeOffset now, int limit)
        {
            Sweep(now);
            if (_entries.Count <= limit) return;
            // Drop the oldest entries down to 90% of the limit so eviction is not triggered on every Set.
            var target = Math.Max(1, (int)(limit * 0.9));
            foreach (var key in _entries.OrderBy(kv => kv.Value.Expires).Take(_entries.Count - target).Select(kv => kv.Key).ToList())
                _entries.Remove(key);
        }
    }

    /// <summary>
    /// Mirror of Baileys <c>makeCacheableSignalKeyStore</c>. Deletions are cached as a tombstone so a later read does not
    /// resurrect the key from a stale inner read; keys not found are not cached. Wrap order must be
    /// <c>Transactional(Cacheable(file))</c> so uncommitted transaction writes never reach the cache.
    /// </summary>
    public sealed class CacheableSignalKeyStore : ISignalKeyStore, IListableSignalKeyStore
    {
        public bool CanListIds => _inner is IListableSignalKeyStore { CanListIds: true };

        /// <summary>Lists the backing store directly (writes are write-through, so it is current).</summary>
        public IAsyncEnumerable<string> ListIdsAsync(SignalKeyType type, CancellationToken ct = default)
            => _inner is IListableSignalKeyStore listable ? listable.ListIdsAsync(type, ct) : EmptyIds();

        private static async IAsyncEnumerable<string> EmptyIds() { await Task.CompletedTask.ConfigureAwait(false); yield break; }

        private sealed class Tombstone { public static readonly Tombstone Instance = new(); }

        private readonly ISignalKeyStore _inner;
        private readonly ISignalCache _cache;
        private readonly ILogger? _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);

        public CacheableSignalKeyStore(ISignalKeyStore inner, ILogger? logger = null, ISignalCache? cache = null, TimeProvider? timeProvider = null)
        {
            _inner = inner;
            _logger = logger;
            _cache = cache ?? new TtlSignalCache(timeProvider: timeProvider);
        }

        private static string CacheKey(SignalKeyType type, string id) => $"{type.Name}.{id}";

        public async ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var data = new Dictionary<string, T>();
                var toFetch = new List<string>();
                foreach (var id in ids.Distinct())
                {
                    if (_cache.TryGet(CacheKey(type, id), out var item))
                    {
                        if (item is T typed) data[id] = type.Clone != null ? type.Clone(typed) : typed;
                        // tombstone: known deleted, absent from the result
                    }
                    else toFetch.Add(id);
                }

                if (toFetch.Count > 0)
                {
                    _logger?.Trace($"loading {toFetch.Count} {type.Name} keys from store");
                    var fetched = await _inner.GetAsync(type, toFetch, ct).ConfigureAwait(false);
                    foreach (var id in toFetch)
                    {
                        if (!fetched.TryGetValue(id, out var item)) continue; // misses are not cached
                        data[id] = item;
                        _cache.Set(CacheKey(type, id), type.Clone != null ? type.Clone(item) : item);
                    }
                }
                return data;
            }
            finally { _gate.Release(); }
        }

        public async ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var entries = data.Entries.ToList();
                foreach (var e in entries)
                    _cache.Set(CacheKey(e.Type, e.Id), e.Value == null ? Tombstone.Instance : e.Type.CloneObject(e.Value));
                _logger?.Trace($"updated cache, keys={entries.Count}");

                try
                {
                    await _inner.SetAsync(data, ct).ConfigureAwait(false);
                }
                catch
                {
                    // The write did not (fully) happen: do not keep values the store does not have.
                    foreach (var e in entries) _cache.Remove(CacheKey(e.Type, e.Id));
                    throw;
                }
            }
            finally { _gate.Release(); }
        }

        public async ValueTask ClearAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _cache.Clear();
                await _inner.ClearAsync(ct).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }
}
