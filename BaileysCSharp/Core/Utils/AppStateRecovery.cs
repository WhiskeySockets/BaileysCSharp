using BaileysCSharp.Core.Exceptions;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>What the resync loop does with a collection after a failed attempt (Baileys <c>resyncAppState</c> catch block).</summary>
    public enum AppStateFailureAction
    {
        /// <summary>Missing key after <see cref="AppStateRecovery.MaxSyncAttempts"/> attempts: park until an app-state key share arrives.</summary>
        Block,
        /// <summary>Retry the collection, forcing a full snapshot.</summary>
        ForceSnapshot,
        /// <summary>Give up on the collection.</summary>
        GiveUp,
    }

    /// <summary>Port of the app-state sync recovery helpers of Baileys <c>chat-utils.ts</c> (<c>MAX_SYNC_ATTEMPTS</c>, <c>isMissingKeyError</c>, <c>isAppStateSyncIrrecoverable</c>).</summary>
    public static class AppStateRecovery
    {
        public const int MaxSyncAttempts = 2;

        /// <summary>WA Web treats these as "Blocked" (waits for the key), not fatal.</summary>
        public static bool IsMissingKeyError(Exception? error) => error is Boom { IsMissingKey: true };

        /// <summary>Missing keys are not checked here; they are handled separately as blocked.</summary>
        public static bool IsAppStateSyncIrrecoverable(Exception? error, int attempts) => attempts >= MaxSyncAttempts;

        /// <summary>Decides the outcome of a failed attempt; <paramref name="attempts"/> is the count including this failure.</summary>
        public static AppStateFailureAction Classify(Exception error, int attempts)
        {
            if (IsMissingKeyError(error))
            {
                return attempts >= MaxSyncAttempts ? AppStateFailureAction.Block : AppStateFailureAction.ForceSnapshot;
            }
            return IsAppStateSyncIrrecoverable(error, attempts) ? AppStateFailureAction.GiveUp : AppStateFailureAction.ForceSnapshot;
        }
    }

    /// <summary>Collections parked on a missing app-state key (Baileys <c>blockedCollections</c>). Thread-safe.</summary>
    public sealed class BlockedCollections
    {
        private readonly HashSet<string> set = new();

        public int Count { get { lock (set) return set.Count; } }
        public void Add(string name) { lock (set) set.Add(name); }
        public void Remove(string name) { lock (set) set.Remove(name); }
        public void Clear() { lock (set) set.Clear(); }

        /// <summary>Returns the blocked names and clears the set.</summary>
        public string[] Drain()
        {
            lock (set)
            {
                var result = set.ToArray();
                set.Clear();
                return result;
            }
        }
    }
}
