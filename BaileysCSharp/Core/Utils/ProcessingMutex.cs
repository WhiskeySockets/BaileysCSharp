namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Async mutual exclusion (Baileys make-mutex.ts). Instance based, <see cref="SemaphoreSlim"/> backed, not thread-affine:
    /// the lock can be held across awaits and is always released in a finally block. Exceptions of the work propagate to the caller.
    /// The keyed overload serialises work per key (e.g. per chat JID) while different keys run concurrently.
    /// </summary>
    public class ProcessingMutex : IDisposable
    {
        private sealed class KeyedEntry
        {
            public readonly SemaphoreSlim Semaphore = new(1, 1);
            public int Refs;
        }

        private readonly SemaphoreSlim semaphoreSlim = new(1, 1);
        private readonly Dictionary<string, KeyedEntry> keyed = new();

        /// <summary>Number of keys currently locked or waited on (entries are removed when idle).</summary>
        internal int ActiveKeyCount { get { lock (keyed) { return keyed.Count; } } }

        public void Dispose()
        {
            semaphoreSlim.Dispose();
        }

        /// <summary>Runs <paramref name="work"/> while holding the global lock of this instance.</summary>
        public async Task RunAsync(Func<Task> work)
        {
            await semaphoreSlim.WaitAsync().ConfigureAwait(false);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                semaphoreSlim.Release();
            }
        }

        /// <summary>Runs <paramref name="work"/> while holding the global lock of this instance and returns its result.</summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> work)
        {
            await semaphoreSlim.WaitAsync().ConfigureAwait(false);
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                semaphoreSlim.Release();
            }
        }

        /// <summary>Runs <paramref name="work"/> while holding the lock for <paramref name="key"/> (FIFO per key).</summary>
        public async Task RunAsync(string key, Func<Task> work)
        {
            KeyedEntry entry;
            lock (keyed)
            {
                if (!keyed.TryGetValue(key, out entry!))
                {
                    keyed[key] = entry = new KeyedEntry();
                }
                entry.Refs++;
            }

            try
            {
                await entry.Semaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    await work().ConfigureAwait(false);
                }
                finally
                {
                    entry.Semaphore.Release();
                }
            }
            finally
            {
                lock (keyed)
                {
                    if (--entry.Refs == 0)
                    {
                        keyed.Remove(key);
                        entry.Semaphore.Dispose();
                    }
                }
            }
        }

        [Obsolete("Use RunAsync. Exceptions of the action now propagate instead of being swallowed.")]
        public Task Mutex(Action action)
        {
            return RunAsync(() =>
            {
                action();
                return Task.CompletedTask;
            });
        }
    }
}
