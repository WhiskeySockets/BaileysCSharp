namespace BaileysCSharp.Core.Auth
{
    /// <summary>One (type, id, value) triple of a <see cref="SignalDataSet"/>; a null value means delete.</summary>
    public readonly record struct SignalDataEntry(SignalKeyType Type, string Id, object? Value);

    /// <summary>Batch of key writes (Baileys <c>SignalDataSet</c>); a null value deletes the key. Last write per (type, id) wins.</summary>
    public sealed class SignalDataSet
    {
        private readonly Dictionary<(SignalKeyType Type, string Id), object?> _entries = new();

        public SignalDataSet Set<T>(SignalKeyType<T> type, string id, T? value) where T : class
        {
            _entries[(type, id)] = value;
            return this;
        }

        public SignalDataSet Set<T>(SignalKeyType<T> type, IEnumerable<KeyValuePair<string, T?>> items) where T : class
        {
            foreach (var kv in items) _entries[(type, kv.Key)] = kv.Value;
            return this;
        }

        public bool IsEmpty => _entries.Count == 0;
        public int Count => _entries.Count;

        public IEnumerable<SignalDataEntry> Entries => _entries.Select(kv => new SignalDataEntry(kv.Key.Type, kv.Key.Id, kv.Value));

        public IEnumerable<SignalKeyType> Types => _entries.Keys.Select(k => k.Type).Distinct();

        public IEnumerable<SignalDataEntry> EntriesOf(SignalKeyType type) => Entries.Where(e => ReferenceEquals(e.Type, type));

        public bool Contains(SignalKeyType type, string id) => _entries.ContainsKey((type, id));

        public bool Remove(SignalKeyType type, string id) => _entries.Remove((type, id));

        /// <summary>Untyped set used by wrappers that forward entries.</summary>
        public SignalDataSet SetObject(SignalKeyType type, string id, object? value)
        {
            if (value != null && !type.ValueType.IsInstanceOfType(value))
                throw new ArgumentException($"Value of type {value.GetType().Name} is not valid for key type {type.Name}.", nameof(value));
            _entries[(type, id)] = value;
            return this;
        }

        /// <summary>A new set containing only the entries of one type.</summary>
        public SignalDataSet Slice(SignalKeyType type)
        {
            var slice = new SignalDataSet();
            foreach (var e in EntriesOf(type)) slice._entries[(e.Type, e.Id)] = e.Value;
            return slice;
        }
    }

    /// <summary>Baileys <c>SignalKeyStore</c>.</summary>
    public interface ISignalKeyStore
    {
        /// <summary>Returns only ids that exist; missing and deleted ids are absent from the result.</summary>
        ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class;

        ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default);

        ValueTask ClearAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Optional capability of a key store (Baileys <c>listIds</c>): lists the ids stored under a key type. Used to delete the message secrets of a
    /// cleared or deleted chat that are no longer in memory; without it only secrets still in memory are deleted.
    /// </summary>
    public interface IListableSignalKeyStore
    {
        /// <summary>False when the store sits on a backing store that cannot list (then <see cref="ListIdsAsync"/> yields nothing).</summary>
        bool CanListIds { get; }

        IAsyncEnumerable<string> ListIdsAsync(SignalKeyType type, CancellationToken ct = default);
    }

    /// <summary>Baileys <c>SignalKeyStoreWithTransaction</c>.</summary>
    public interface ISignalKeyStoreWithTransaction : ISignalKeyStore
    {
        bool IsInTransaction { get; }

        /// <summary>Runs <paramref name="work"/> in a transaction serialised per <paramref name="key"/>; nested calls join the outer transaction.</summary>
        Task<T> TransactionAsync<T>(Func<Task<T>> work, string key, CancellationToken ct = default);
    }

    public static class SignalKeyStoreExtensions
    {
        public static async ValueTask<T?> GetOneAsync<T>(this ISignalKeyStore store, SignalKeyType<T> type, string id, CancellationToken ct = default) where T : class
        {
            var result = await store.GetAsync(type, [id], ct).ConfigureAwait(false);
            return result.TryGetValue(id, out var value) ? value : null;
        }

        public static ValueTask SetOneAsync<T>(this ISignalKeyStore store, SignalKeyType<T> type, string id, T? value, CancellationToken ct = default) where T : class
            => store.SetAsync(new SignalDataSet().Set(type, id, value), ct);

        public static async Task TransactionAsync(this ISignalKeyStoreWithTransaction store, Func<Task> work, string key, CancellationToken ct = default)
            => await store.TransactionAsync(async () => { await work().ConfigureAwait(false); return true; }, key, ct).ConfigureAwait(false);
    }
}
