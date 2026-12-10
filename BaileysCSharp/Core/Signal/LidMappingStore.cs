using System.Collections.Concurrent;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>
    /// Baileys <c>LIDMappingStore</c> (<c>Signal/lid-mapping.ts</c>): the phone number (PN) to LID mapping, persisted under the
    /// <c>lid-mapping</c> key type as <c>{pnUser} -> lidUser</c> and <c>{lidUser}_reverse -> pnUser</c>, with an in-memory cache and a
    /// USync <c>lid</c> protocol fallback for PNs that are not known yet.
    /// </summary>
    public sealed class LidMappingStore : IDisposable
    {
        private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(3);
        private static readonly TimeSpan NoMappingTtl = TimeSpan.FromMinutes(10);

        private readonly TtlCache _cache;
        private readonly ConcurrentDictionary<string, DateTimeOffset> _noMapping = new();
        private readonly ISignalKeyStoreWithTransaction _keys;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly Func<IReadOnlyList<string>, Task<IReadOnlyList<LidMapping>?>>? _pnToLid;

        private readonly ConcurrentDictionary<string, Task<IReadOnlyList<LidMapping>?>> _inflightLid = new();
        private readonly ConcurrentDictionary<string, Task<IReadOnlyList<LidMapping>?>> _inflightPn = new();

        /// <param name="pnToLid">Resolves unknown PNs (normalized <c>user@s.whatsapp.net</c> jids) through USync; null disables the network fallback.</param>
        public LidMappingStore(ISignalKeyStoreWithTransaction keys, ILogger logger,
            Func<IReadOnlyList<string>, Task<IReadOnlyList<LidMapping>?>>? pnToLid = null, TimeProvider? timeProvider = null)
        {
            _keys = keys;
            _logger = logger;
            _pnToLid = pnToLid;
            _time = timeProvider ?? TimeProvider.System;
            _cache = new TtlCache(CacheTtl, _time);
        }

        /// <summary>
        /// Baileys <c>storeLIDPNMappings</c>. A pair is accepted as (lid, pn) or swapped; anything else is dropped with a warning.
        /// Pairs that are already stored are skipped.
        /// </summary>
        public async Task StoreLidPnMappingsAsync(IEnumerable<LidMapping> pairs)
        {
            var validated = new List<(string PnUser, string LidUser)>();
            foreach (var (pnArg, lidArg) in pairs.Select(p => (p.Pn, p.Lid)))
            {
                // Baileys names the fields {lid, pn} but accepts either order
                var lid = lidArg;
                var pn = pnArg;
                if (IsPnUser(lid) && IsLidUser(pn))
                {
                    (lid, pn) = (pn, lid);
                }

                if (!(IsLidUser(lid) && IsPnUser(pn)))
                {
                    _logger.Warn($"Invalid LID-PN mapping: {lidArg}, {pnArg}");
                    continue;
                }

                var lidDecoded = JidDecode(lid);
                var pnDecoded = JidDecode(pn);
                if (lidDecoded == null || pnDecoded == null) continue;

                validated.Add((pnDecoded.User, lidDecoded.User));
            }

            if (validated.Count == 0) return;

            var existing = new Dictionary<string, string>();
            var cacheMisses = new HashSet<string>();
            foreach (var (pnUser, _) in validated)
            {
                if (_cache.TryGet($"pn:{pnUser}", out var cached))
                    existing[pnUser] = cached;
                else
                    cacheMisses.Add(pnUser);
            }

            if (cacheMisses.Count > 0)
            {
                var stored = await _keys.GetAsync(SignalKeyTypes.LidMapping, cacheMisses.ToList()).ConfigureAwait(false);
                foreach (var pnUser in cacheMisses)
                {
                    if (stored.TryGetValue(pnUser, out var existingLidUser) && !string.IsNullOrEmpty(existingLidUser))
                    {
                        existing[pnUser] = existingLidUser;
                        _cache.Set($"pn:{pnUser}", existingLidUser);
                        _cache.Set($"lid:{existingLidUser}", pnUser);
                    }
                }
            }

            var pairMap = new Dictionary<string, string>();
            foreach (var (pnUser, lidUser) in validated)
            {
                if (existing.TryGetValue(pnUser, out var existingLid) && existingLid == lidUser)
                {
                    _logger.Debug(new { pnUser, lidUser }, "LID mapping already exists, skipping");
                    continue;
                }
                pairMap[pnUser] = lidUser;
            }

            if (pairMap.Count == 0) return;

            _logger.Trace(new { pairMap }, $"Storing {pairMap.Count} pn mappings");

            var batch = new SignalDataSet();
            foreach (var (pnUser, lidUser) in pairMap)
            {
                batch.Set(SignalKeyTypes.LidMapping, pnUser, lidUser);
                batch.Set(SignalKeyTypes.LidMapping, SignalKeyIds.LidMappingReverse(lidUser), pnUser);
            }

            await _keys.TransactionAsync(async () => await _keys.SetAsync(batch).ConfigureAwait(false), "lid-mapping").ConfigureAwait(false);

            // cache is updated only after the write succeeded
            foreach (var (pnUser, lidUser) in pairMap)
            {
                _cache.Set($"pn:{pnUser}", lidUser);
                _cache.Set($"lid:{lidUser}", pnUser);
                _noMapping.TryRemove(pnUser, out _);
            }
        }

        /// <summary>Baileys <c>getLIDForPN</c>: the LID jid (with the device of <paramref name="pn"/>) or null.</summary>
        /// <param name="useUSync">False (Baileys <c>{ useUSync: false }</c>) answers from the store and cache only, never the network.</param>
        public async Task<string?> GetLidForPnAsync(string pn, bool useUSync = true)
        {
            var result = await GetLidsForPnsAsync([pn], useUSync).ConfigureAwait(false);
            var lid = result?.FirstOrDefault()?.Lid;
            return string.IsNullOrEmpty(lid) ? null : lid;
        }

        /// <summary>Baileys <c>getLIDsForPNs</c>: concurrent identical lookups share one execution.</summary>
        public async Task<IReadOnlyList<LidMapping>?> GetLidsForPnsAsync(IReadOnlyCollection<string> pns, bool useUSync = true)
        {
            if (pns.Count == 0) return null;

            // local-only and network lookups of the same PNs must not share one in-flight execution (Baileys local: / lookup: prefixes)
            var key = (useUSync ? "lookup:" : "local:") + string.Join(",", pns.Distinct().OrderBy(p => p, StringComparer.Ordinal));
            if (_inflightLid.TryGetValue(key, out var inflight))
            {
                _logger.Trace($"Coalescing getLIDsForPNs request for {pns.Count} PNs");
                return await inflight.ConfigureAwait(false);
            }

            var task = GetLidsForPnsImplAsync(pns, useUSync);
            if (!_inflightLid.TryAdd(key, task))
            {
                return await task.ConfigureAwait(false);
            }

            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                _inflightLid.TryRemove(key, out _);
            }
        }

        private async Task<IReadOnlyList<LidMapping>?> GetLidsForPnsImplAsync(IReadOnlyCollection<string> pns, bool useUSync)
        {
            var usyncFetch = new Dictionary<string, List<uint>>();
            var successful = new Dictionary<string, LidMapping>();
            var pending = new List<(string Pn, string PnUser, FullJid Decoded)>();

            bool AddResolved(string pn, FullJid decoded, string lidUser)
            {
                if (string.IsNullOrEmpty(lidUser))
                {
                    _logger.Warn($"Invalid or empty LID user for PN {pn}: lidUser = \"{lidUser}\"");
                    return false;
                }

                // keep the PN device on the LID to maintain device separation
                var pnDevice = decoded.Device ?? 0;
                var deviceSpecificLid = $"{lidUser}{(pnDevice != 0 ? $":{pnDevice}" : "")}@{(decoded.Server == "hosted" ? "hosted.lid" : "lid")}";
                _logger.Trace($"getLIDForPN: {pn} -> {deviceSpecificLid} (user mapping with device {pnDevice})");
                successful[pn] = new LidMapping(pn, deviceSpecificLid);
                return true;
            }

            foreach (var pn in pns)
            {
                if (!IsPnUser(pn) && !IsHostedPnUser(pn)) continue;

                var decoded = JidDecode(pn);
                if (decoded == null) continue;

                if (_cache.TryGet($"pn:{decoded.User}", out var cached) && !string.IsNullOrEmpty(cached))
                {
                    AddResolved(pn, decoded, cached);
                    continue;
                }

                pending.Add((pn, decoded.User, decoded));
            }

            if (pending.Count > 0)
            {
                var pnUsers = pending.Select(p => p.PnUser).Distinct().ToList();
                var stored = await _keys.GetAsync(SignalKeyTypes.LidMapping, pnUsers).ConfigureAwait(false);
                foreach (var pnUser in pnUsers)
                {
                    if (stored.TryGetValue(pnUser, out var lidUser) && !string.IsNullOrEmpty(lidUser))
                    {
                        _cache.Set($"pn:{pnUser}", lidUser);
                        _cache.Set($"lid:{lidUser}", pnUser);
                    }
                }

                var now = _time.GetUtcNow();
                foreach (var (pn, pnUser, decoded) in pending)
                {
                    if (_cache.TryGet($"pn:{pnUser}", out var cached) && !string.IsNullOrEmpty(cached))
                    {
                        AddResolved(pn, decoded, cached);
                        continue;
                    }

                    if (_pnToLid == null || !useUSync) continue;

                    // an unknown PN is not asked again for a while (every session operation of a PN without LID would otherwise hit the network)
                    if (_noMapping.TryGetValue(pnUser, out var until) && until > now) continue;

                    _logger.Trace($"No LID mapping found for PN user {pnUser}; batch getting from USync");
                    var device = decoded.Device ?? 0;
                    var normalizedPn = JidNormalizedUser(pn);
                    if (IsHostedPnUser(normalizedPn))
                    {
                        normalizedPn = $"{pnUser}@s.whatsapp.net";
                    }

                    if (!usyncFetch.TryGetValue(normalizedPn, out var devices))
                    {
                        usyncFetch[normalizedPn] = devices = new List<uint>();
                    }
                    devices.Add(device);
                }
            }

            if (usyncFetch.Count > 0)
            {
                IReadOnlyList<LidMapping>? result = null;
                try
                {
                    result = await _pnToLid!(usyncFetch.Keys.ToList()).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warn(new { ex.Message }, "USync LID lookup failed");
                }

                if (result is { Count: > 0 })
                {
                    await StoreLidPnMappingsAsync(result).ConfigureAwait(false);
                    foreach (var pair in result)
                    {
                        var pnUser = JidDecode(pair.Pn)?.User;
                        if (pnUser == null) continue;
                        var lidUser = JidDecode(pair.Lid)?.User;
                        if (lidUser == null) continue;
                        if (!usyncFetch.TryGetValue(pair.Pn, out var devices)) continue;

                        foreach (var device in devices)
                        {
                            var deviceSpecificLid = $"{lidUser}{(device != 0 ? $":{device}" : "")}@{(device == 99 ? "hosted.lid" : "lid")}";
                            var deviceSpecificPn = $"{pnUser}{(device != 0 ? $":{device}" : "")}@{(device == 99 ? "hosted" : "s.whatsapp.net")}";
                            _logger.Trace($"getLIDForPN: USYNC success for {pair.Pn} -> {deviceSpecificLid} (user mapping with device {device})");
                            successful[deviceSpecificPn] = new LidMapping(deviceSpecificPn, deviceSpecificLid);
                        }
                    }
                }
                else
                {
                    _logger.Warn("USync fetch yielded no results for pending PNs");
                }

                var until = _time.GetUtcNow() + NoMappingTtl;
                foreach (var normalizedPn in usyncFetch.Keys)
                {
                    var user = JidDecode(normalizedPn)?.User;
                    if (user != null && !_cache.TryGet($"pn:{user}", out _) && result != null)
                    {
                        _noMapping[user] = until;
                    }
                }
            }

            return successful.Count > 0 ? successful.Values.ToList() : null;
        }

        /// <summary>Baileys <c>getPNForLID</c>: the PN jid (with the device of <paramref name="lid"/>, <c>user:device@s.whatsapp.net</c> as upstream) or null.</summary>
        public async Task<string?> GetPnForLidAsync(string lid)
        {
            var result = await GetPnsForLidsAsync([lid]).ConfigureAwait(false);
            var pn = result?.FirstOrDefault()?.Pn;
            return string.IsNullOrEmpty(pn) ? null : pn;
        }

        /// <summary>Baileys <c>getPNsForLIDs</c> (store only, there is no network fallback for the reverse direction).</summary>
        public async Task<IReadOnlyList<LidMapping>?> GetPnsForLidsAsync(IReadOnlyCollection<string> lids)
        {
            if (lids.Count == 0) return null;

            var key = string.Join(",", lids.Distinct().OrderBy(l => l, StringComparer.Ordinal));
            if (_inflightPn.TryGetValue(key, out var inflight))
            {
                _logger.Trace($"Coalescing getPNsForLIDs request for {lids.Count} LIDs");
                return await inflight.ConfigureAwait(false);
            }

            var task = GetPnsForLidsImplAsync(lids);
            if (!_inflightPn.TryAdd(key, task))
            {
                return await task.ConfigureAwait(false);
            }

            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                _inflightPn.TryRemove(key, out _);
            }
        }

        private async Task<IReadOnlyList<LidMapping>?> GetPnsForLidsImplAsync(IReadOnlyCollection<string> lids)
        {
            var successful = new Dictionary<string, LidMapping>();
            var pending = new List<(string Lid, string LidUser, FullJid Decoded)>();

            bool AddResolved(string lid, FullJid decoded, string pnUser)
            {
                if (string.IsNullOrEmpty(pnUser)) return false;

                var lidDevice = decoded.Device ?? 0;
                var pnJid = $"{pnUser}:{lidDevice}@{(decoded.DomainType == Domains.HostedLid ? "hosted" : "s.whatsapp.net")}";
                _logger.Trace($"Found reverse mapping: {lid} -> {pnJid}");
                successful[lid] = new LidMapping(pnJid, lid);
                return true;
            }

            foreach (var lid in lids)
            {
                if (!IsLidUser(lid) && !IsHostedLidUser(lid)) continue;

                var decoded = JidDecode(lid);
                if (decoded == null) continue;

                if (_cache.TryGet($"lid:{decoded.User}", out var cached) && !string.IsNullOrEmpty(cached))
                {
                    AddResolved(lid, decoded, cached);
                    continue;
                }

                pending.Add((lid, decoded.User, decoded));
            }

            if (pending.Count > 0)
            {
                var reverseKeys = pending.Select(p => SignalKeyIds.LidMappingReverse(p.LidUser)).Distinct().ToList();
                var stored = await _keys.GetAsync(SignalKeyTypes.LidMapping, reverseKeys).ConfigureAwait(false);

                foreach (var (lid, lidUser, decoded) in pending)
                {
                    if (!_cache.TryGet($"lid:{lidUser}", out var pnUser) || string.IsNullOrEmpty(pnUser))
                    {
                        if (stored.TryGetValue(SignalKeyIds.LidMappingReverse(lidUser), out var storedPn) && !string.IsNullOrEmpty(storedPn))
                        {
                            pnUser = storedPn;
                            _cache.Set($"lid:{lidUser}", pnUser);
                            _cache.Set($"pn:{pnUser}", lidUser);
                        }
                    }

                    if (!string.IsNullOrEmpty(pnUser))
                    {
                        AddResolved(lid, decoded, pnUser);
                    }
                    else
                    {
                        _logger.Trace($"No reverse mapping found for LID user: {lidUser}");
                    }
                }
            }

            return successful.Count > 0 ? successful.Values.ToList() : null;
        }

        public void Dispose()
        {
            _cache.Clear();
            _noMapping.Clear();
        }

        /// <summary>String cache with a sliding TTL (Baileys: lru-cache with <c>ttl</c> and <c>updateAgeOnGet</c>).</summary>
        private sealed class TtlCache
        {
            private const int PurgeThreshold = 50_000;
            private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Expires)> _items = new();
            private readonly TimeSpan _ttl;
            private readonly TimeProvider _time;

            public TtlCache(TimeSpan ttl, TimeProvider time)
            {
                _ttl = ttl;
                _time = time;
            }

            public bool TryGet(string key, out string value)
            {
                var now = _time.GetUtcNow();
                if (_items.TryGetValue(key, out var entry))
                {
                    if (entry.Expires > now)
                    {
                        value = entry.Value;
                        _items[key] = (entry.Value, now + _ttl);
                        return true;
                    }
                    _items.TryRemove(key, out _);
                }
                value = "";
                return false;
            }

            public void Set(string key, string value)
            {
                var now = _time.GetUtcNow();
                _items[key] = (value, now + _ttl);
                if (_items.Count > PurgeThreshold)
                {
                    foreach (var kv in _items)
                    {
                        if (kv.Value.Expires <= now) _items.TryRemove(kv.Key, out _);
                    }
                }
            }

            public void Clear() => _items.Clear();
        }
    }
}
