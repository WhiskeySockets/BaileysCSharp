using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>A device entry of a <c>devices</c> notification: its jid plus the decoded parts.</summary>
    public sealed record DeviceNotificationEntry(string Jid, string User, string Server, uint? Device);

    /// <summary>
    /// Baileys <c>userDevicesCache</c> + <c>devicesMutex</c>: the usync device lists per user (5 minute TTL), with all writes
    /// serialised so a usync refresh and a device notification cannot interleave.
    /// </summary>
    public sealed class UserDevicesCache : IDisposable
    {
        /// <summary>Baileys <c>DEFAULT_CACHE_TTLS.USER_DEVICES</c>.</summary>
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

        private readonly TtlSignalCache _cache;
        private readonly ProcessingMutex _mutex = new();
        private readonly ILogger? _logger;

        public UserDevicesCache(TimeProvider? timeProvider = null, ILogger? logger = null, TimeSpan? ttl = null)
        {
            _cache = new TtlSignalCache(ttl ?? DefaultTtl, timeProvider: timeProvider);
            _logger = logger;
        }

        public int Count => _cache.Count;

        public void Dispose() => _mutex.Dispose();

        /// <summary>The cached devices of <paramref name="user"/> (a copy), or false when absent or expired.</summary>
        public bool TryGet(string user, out FullJid[] devices)
        {
            if (_cache.TryGet(user, out var value) && value is FullJid[] list)
            {
                devices = (FullJid[])list.Clone();
                return true;
            }

            devices = [];
            return false;
        }

        /// <summary>Stores the device lists of several users under the devices mutex.</summary>
        public Task SetManyAsync(IEnumerable<KeyValuePair<string, FullJid[]>> items)
            => _mutex.RunAsync(() =>
            {
                foreach (var item in items) _cache.Set(item.Key, item.Value.ToArray());
                return Task.CompletedTask;
            });

        public Task RemoveAsync(string user)
            => _mutex.RunAsync(() => { _cache.Remove(user); return Task.CompletedTask; });

        /// <summary>
        /// Baileys <c>handleDevicesNotification</c> (the cache part): <c>update</c> drops the user's cached list; <c>add</c> / <c>remove</c> apply the
        /// delta to a cached list (and delete the sessions of removed devices); without a cached baseline the delta is not applied, so the
        /// next usync fetches the complete list.
        /// </summary>
        public Task ApplyNotificationAsync(string tag, string? deviceHash, IReadOnlyList<DeviceNotificationEntry> entries,
            Func<IReadOnlyList<string>, Task>? deleteSessions = null)
            => _mutex.RunAsync(async () =>
            {
                foreach (var group in entries.GroupBy(e => e.User))
                {
                    var user = group.Key;
                    var userEntries = group.ToList();

                    if (tag == "update")
                    {
                        _logger?.Debug($"{user}'s device list updated, dropping cached devices");
                        _cache.Remove(user);
                        continue;
                    }

                    if (tag == "remove" && deleteSessions != null)
                    {
                        await deleteSessions(userEntries.Select(e => e.Jid).ToList()).ConfigureAwait(false);
                    }

                    if (!TryGet(user, out var existing) || existing.Length == 0)
                    {
                        // no baseline yet: caching just the notification entries would make a partial list look authoritative
                        _logger?.Debug(new { user, tag }, "device list not cached, deferring to USync refresh");
                        continue;
                    }

                    var affected = new HashSet<uint?>(userEntries.Select(e => e.Device));
                    FullJid[] updated;
                    switch (tag)
                    {
                        case "add":
                            _logger?.Info(new { deviceHash, count = userEntries.Count }, "devices added");
                            updated = existing.Where(d => !affected.Contains(d.Device))
                                .Concat(userEntries.Select(e => new FullJid { User = e.User, Server = e.Server, Device = e.Device, DomainType = DomainTypeOf(e.Server) }))
                                .ToArray();
                            break;
                        case "remove":
                            _logger?.Info(new { deviceHash, count = userEntries.Count }, "devices removed");
                            updated = existing.Where(d => !affected.Contains(d.Device)).ToArray();
                            break;
                        default:
                            _logger?.Debug(new { tag }, "Unknown device list change tag");
                            continue;
                    }

                    if (updated.Length == 0) _cache.Remove(user);
                    else _cache.Set(user, updated);
                }
            });

        private static int? DomainTypeOf(string server) => server switch
        {
            "lid" => Domains.Lid,
            "hosted" => Domains.Hosted,
            "hosted.lid" => Domains.HostedLid,
            _ => Domains.Whatsapp,
        };
    }
}
