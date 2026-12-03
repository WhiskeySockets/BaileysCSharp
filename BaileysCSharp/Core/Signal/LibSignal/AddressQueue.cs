namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>
    /// Serializes work per key (libsignal-node's queue_job). Different keys run in parallel; work for
    /// the same key runs one at a time. Not re-entrant: do not call Run for the same key from inside
    /// the delegate. Entries are removed again once no caller is using them.
    /// </summary>
    public sealed class AddressQueue
    {
        private sealed class Entry
        {
            public readonly SemaphoreSlim Gate = new(1, 1);
            public int Users;
        }

        private readonly Dictionary<string, Entry> entries = new();

        public async Task<T> RunAsync<T>(string key, Func<Task<T>> work)
        {
            var entry = Acquire(key);
            await entry.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                entry.Gate.Release();
                Release(key, entry);
            }
        }

        public Task RunAsync(string key, Func<Task> work)
            => RunAsync<object?>(key, async () => { await work().ConfigureAwait(false); return null; });

        private Entry Acquire(string key)
        {
            lock (entries)
            {
                if (!entries.TryGetValue(key, out var entry))
                {
                    entry = new Entry();
                    entries[key] = entry;
                }
                entry.Users++;
                return entry;
            }
        }

        private void Release(string key, Entry entry)
        {
            lock (entries)
            {
                if (--entry.Users == 0)
                {
                    entries.Remove(key);
                    entry.Gate.Dispose();
                }
            }
        }
    }
}
