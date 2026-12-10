using System.Collections.Concurrent;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Outcome of <see cref="IdentityChangeHandler.HandleAsync"/> (Baileys <c>IdentityChangeResult</c>).</summary>
    public enum IdentityChangeAction
    {
        NoIdentityNode,
        InvalidNotification,
        SkippedCompanionDevice,
        SkippedSelfPrimary,
        Debounced,
        SkippedOffline,
        SkippedNoSession,
        SessionRefreshed,
        SessionRefreshFailed,
    }

    public sealed record IdentityChangeResult(IdentityChangeAction Action, uint? Device = null, Exception? Error = null);

    /// <summary>Per-jid debounce of identity-change session refreshes (Baileys <c>identityAssertDebounce</c>, a 5 second TTL cache).</summary>
    public sealed class IdentityDebounceCache
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

        private readonly ConcurrentDictionary<string, DateTimeOffset> _entries = new();
        private readonly TimeProvider _time;

        public IdentityDebounceCache(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

        public bool Contains(string jid)
        {
            if (!_entries.TryGetValue(jid, out var expires)) return false;
            if (expires > _time.GetUtcNow()) return true;
            _entries.TryRemove(new KeyValuePair<string, DateTimeOffset>(jid, expires));
            return false;
        }

        public void Set(string jid)
        {
            var now = _time.GetUtcNow();
            foreach (var kv in _entries)
            {
                if (kv.Value <= now) _entries.TryRemove(kv);
            }
            _entries[jid] = now + Ttl;
        }

        public void Clear() => _entries.Clear();
    }

    /// <summary>Everything the handler needs from the socket (Baileys <c>IdentityChangeContext</c>).</summary>
    public sealed class IdentityChangeContext
    {
        public string? MeId { get; init; }
        public string? MeLid { get; init; }
        public required Func<string, Task<bool>> ValidateSession { get; init; }
        public required Func<IReadOnlyList<string>, bool, Task> AssertSessions { get; init; }
        public required IdentityDebounceCache DebounceCache { get; init; }
        public required ILogger Logger { get; init; }
        /// <summary>Invoked right before the session refresh (fire-and-forget side effects such as tctoken re-issuance); must not throw.</summary>
        public Action<string>? OnBeforeSessionRefresh { get; init; }
        /// <summary>
        /// Jids whose session refresh is running (Baileys <c>inFlightRefreshes</c>, M11): a notification for a jid still being refreshed is
        /// skipped as <see cref="IdentityChangeAction.Debounced"/>, even when the debounce TTL has elapsed. Optional: when omitted one set is kept per
        /// <see cref="DebounceCache"/> (already per socket).
        /// </summary>
        public ISet<string>? InFlightRefreshes { get; init; }
    }

    /// <summary>Baileys <c>Utils/identity-change-handler.ts</c>: reaction to an <c>encrypt</c> notification carrying an <c>identity</c> child.</summary>
    public static class IdentityChangeHandler
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IdentityDebounceCache, HashSet<string>> InFlightByDebounceCache = new();

        public static async Task<IdentityChangeResult> HandleAsync(BinaryNode node, IdentityChangeContext ctx)
        {
            var inFlightRefreshes = ctx.InFlightRefreshes ?? InFlightByDebounceCache.GetValue(ctx.DebounceCache, _ => new HashSet<string>());
            var from = node.getattr("from");
            if (string.IsNullOrEmpty(from))
            {
                return new IdentityChangeResult(IdentityChangeAction.InvalidNotification);
            }

            if (GetBinaryNodeChild(node, "identity") == null)
            {
                return new IdentityChangeResult(IdentityChangeAction.NoIdentityNode);
            }

            ctx.Logger.Info(new { jid = from }, "identity changed");

            var decoded = JidUtils.JidDecode(from);
            if (decoded?.Device is { } device && device != 0)
            {
                ctx.Logger.Debug(new { jid = from, device }, "ignoring identity change from companion device");
                return new IdentityChangeResult(IdentityChangeAction.SkippedCompanionDevice, device);
            }

            var isSelfPrimary = !string.IsNullOrEmpty(ctx.MeId)
                && (JidUtils.AreJidsSameUser(from, ctx.MeId) || (!string.IsNullOrEmpty(ctx.MeLid) && JidUtils.AreJidsSameUser(from, ctx.MeLid)));
            if (isSelfPrimary)
            {
                ctx.Logger.Info(new { jid = from }, "self primary identity changed");
                return new IdentityChangeResult(IdentityChangeAction.SkippedSelfPrimary);
            }

            if (ctx.DebounceCache.Contains(from))
            {
                ctx.Logger.Debug(new { jid = from }, "skipping identity assert (debounced)");
                return new IdentityChangeResult(IdentityChangeAction.Debounced);
            }

            // M11: even when the debounce TTL elapsed, a previous refresh of this jid may still be running; skip instead of racing it.
            // Reported as Debounced like Baileys (a new variant would break exhaustive switches of callers).
            bool refreshing;
            lock (inFlightRefreshes) refreshing = inFlightRefreshes.Contains(from);
            if (refreshing)
            {
                ctx.Logger.Debug(new { jid = from }, "skipping identity assert (refresh already in flight)");
                return new IdentityChangeResult(IdentityChangeAction.Debounced);
            }

            ctx.DebounceCache.Set(from);

            var isOfflineNotification = !string.IsNullOrEmpty(node.getattr("offline"));
            var hasExistingSession = await ctx.ValidateSession(from).ConfigureAwait(false);

            if (!hasExistingSession)
            {
                ctx.Logger.Debug(new { jid = from }, "no old session, skipping session refresh");
                return new IdentityChangeResult(IdentityChangeAction.SkippedNoSession);
            }

            ctx.Logger.Debug(new { jid = from }, "old session exists, will refresh session");

            if (isOfflineNotification)
            {
                ctx.Logger.Debug(new { jid = from }, "skipping session refresh during offline processing");
                return new IdentityChangeResult(IdentityChangeAction.SkippedOffline);
            }

            ctx.OnBeforeSessionRefresh?.Invoke(from);

            lock (inFlightRefreshes) inFlightRefreshes.Add(from);
            try
            {
                await ctx.AssertSessions([from], true).ConfigureAwait(false);
                return new IdentityChangeResult(IdentityChangeAction.SessionRefreshed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.Logger.Warn(new { ex.Message, jid = from }, "failed to assert sessions after identity change");
                return new IdentityChangeResult(IdentityChangeAction.SessionRefreshFailed, Error: ex);
            }
            finally
            {
                lock (inFlightRefreshes) inFlightRefreshes.Remove(from);
            }
        }
    }
}
