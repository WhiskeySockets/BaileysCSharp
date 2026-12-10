using System.Collections.Concurrent;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>
    /// Thread-safe in-memory <see cref="ISignalKeyStore"/>, namespaced by key type (unlike the legacy
    /// <see cref="MemoryKeyStore"/>, which keys by id alone). Values are cloned on write and read when the
    /// key type defines a clone hook, so callers cannot mutate stored state by aliasing.
    /// </summary>
    public sealed class InMemorySignalKeyStore : ISignalKeyStore, IListableSignalKeyStore
    {
        public bool CanListIds => true;

        public async IAsyncEnumerable<string> ListIdsAsync(SignalKeyType type, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            foreach (var (name, id) in _data.Keys.ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (name == type.Name) yield return id;
            }
        }

        private readonly ConcurrentDictionary<(string Type, string Id), object> _data = new();

        public int Count => _data.Count;

        public ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class
        {
            ct.ThrowIfCancellationRequested();
            var result = new Dictionary<string, T>();
            foreach (var id in ids)
            {
                if (_data.TryGetValue((type.Name, id), out var value))
                    result[id] = type.Clone != null ? type.Clone((T)value) : (T)value;
            }
            return new ValueTask<IReadOnlyDictionary<string, T>>(result);
        }

        public ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var e in data.Entries)
            {
                if (e.Value == null) _data.TryRemove((e.Type.Name, e.Id), out _);
                else _data[(e.Type.Name, e.Id)] = e.Type.CloneObject(e.Value);
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken ct = default)
        {
            _data.Clear();
            return ValueTask.CompletedTask;
        }
    }
}
