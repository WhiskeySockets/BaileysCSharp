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

        public T Run<T>(string key, Func<T> work)
        {
            var entry = Acquire(key);
            entry.Gate.Wait();
            try
            {
                return work();
            }
            finally
            {
                entry.Gate.Release();
                Release(key, entry);
            }
        }

        public void Run(string key, Action work)
        {
            Run<object?>(key, () => { work(); return null; });
        }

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
