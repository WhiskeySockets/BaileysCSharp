using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Privacy tokens (Baileys <c>tc-token-utils.ts</c>): the trusted-contact token a peer issued to us is stored under the
    /// <c>tctoken</c> key as <c>{token, timestamp}</c> (our own issuance time as <c>senderTimestamp</c>), keyed by the contact's LID
    /// when known. A sentinel <c>__index</c> entry lists the tracked ids for pruning.
    /// </summary>
    public static class TcTokenUtils
    {
        /// <summary>Sentinel id under the <c>tctoken</c> key holding a JSON array of tracked storage JIDs.</summary>
        public const string IndexKey = "__index";

        private const long BucketDuration = 604800; // 7 days
        private const int NumBuckets = 4;           // ~28-day rolling window

        // phone-number pattern of WA bots, applied to the user part so @c.us and @s.whatsapp.net behave the same
        private static readonly Regex BotPhone = new(@"^1313555\d{4}$|^131655500\d{2}$", RegexOptions.Compiled);

        /// <summary>Baileys <c>PSA_WID</c>.</summary>
        public const string PsaWid = "0@c.us";

        /// <summary>Baileys <c>isJidBot</c>.</summary>
        public static bool IsJidBot(string? jid)
            => !string.IsNullOrEmpty(jid) && jid.EndsWith("@c.us", StringComparison.Ordinal) && BotPhone.IsMatch(jid.Split('@')[0]);

        /// <summary>Baileys <c>isJidMetaAI</c> (<c>@bot</c> server).</summary>
        public static bool IsJidMetaAI(string? jid) => jid != null && jid.EndsWith("@bot", StringComparison.Ordinal);

        /// <summary>
        /// WA Web's <c>Wid.isRegularUser()</c> (user, not PSA, not bot): gates tctoken storage against malformed notifications.
        /// Works for pre- and post-normalised jids (<c>@c.us</c> or <c>@s.whatsapp.net</c>).
        /// </summary>
        public static bool IsRegularUser(string? jid)
        {
            var user = JidUtils.JidDecode(jid)?.User;
            if (string.IsNullOrEmpty(jid) || string.IsNullOrEmpty(user)) return false;
            if (user == "0") return false;
            if (BotPhone.IsMatch(user)) return false;
            if (IsJidMetaAI(jid)) return false;
            return JidUtils.IsPnUser(jid) || JidUtils.IsLidUser(jid) || JidUtils.IsHostedPnUser(jid) || JidUtils.IsHostedLidUser(jid)
                   || jid.EndsWith("@c.us", StringComparison.Ordinal);
        }

        private static long Now(TimeProvider? time) => (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();

        /// <summary>Baileys <c>isTcTokenExpired</c>: expired when older than the start of the bucket 3 buckets (3 weeks) back; unparseable counts as expired.</summary>
        public static bool IsTcTokenExpired(long? timestamp, TimeProvider? time = null)
        {
            if (timestamp == null) return true;
            var currentBucket = Now(time) / BucketDuration;
            var cutoffBucket = currentBucket - (NumBuckets - 1);
            return timestamp.Value < cutoffBucket * BucketDuration;
        }

        public static bool IsTcTokenExpired(string? timestamp, TimeProvider? time = null)
            => IsTcTokenExpired(long.TryParse(timestamp, out var ts) ? ts : (long?)null, time);

        /// <summary>Baileys <c>shouldSendNewTcToken</c>: our token is issued once per 7 day bucket.</summary>
        public static bool ShouldSendNewTcToken(long? senderTimestamp, TimeProvider? time = null)
        {
            if (senderTimestamp == null) return true;
            return Now(time) / BucketDuration > senderTimestamp.Value / BucketDuration;
        }

        /// <summary>Baileys <c>readTcTokenIndex</c>.</summary>
        public static async Task<List<string>> ReadIndexAsync(ISignalKeyStore keys)
        {
            var entry = await keys.GetOneAsync(SignalKeyTypes.TcToken, IndexKey).ConfigureAwait(false);
            if (entry == null || entry.Token.Length == 0) return [];
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(entry.Token);
                return parsed?.Where(j => !string.IsNullOrEmpty(j) && j != IndexKey).ToList() ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        /// <summary>Baileys <c>buildMergedTcTokenIndexWrite</c>: adds the merged index (persisted + added) to <paramref name="set"/>.</summary>
        public static async Task AddMergedIndexAsync(ISignalKeyStore keys, SignalDataSet set, IEnumerable<string> addedJids)
        {
            var merged = new List<string>(await ReadIndexAsync(keys).ConfigureAwait(false));
            var seen = new HashSet<string>(merged, StringComparer.Ordinal);
            foreach (var jid in addedJids)
            {
                if (!string.IsNullOrEmpty(jid) && jid != IndexKey && seen.Add(jid)) merged.Add(jid);
            }

            set.Set(SignalKeyTypes.TcToken, IndexKey, new TcTokenEntry { Token = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(merged)) });
        }

        // one lock set per key store: the index read, merge and write of two concurrent callers must not interleave (a lost addition would
        // drop a contact from pruning); the store itself has no cross-call record lock
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ISignalKeyStore, BaileysCSharp.Core.Signal.LibSignal.AddressQueue> TokenLocks = new();

        /// <summary>
        /// Baileys <c>commitTcTokenWithIndex</c>: atomically commits a tctoken index update and the accompanying per-jid token writes.
        /// The read, merge and write run under a lock on the <c>__index</c> record plus every record in <paramref name="updates"/>
        /// (acquired in a fixed order), so concurrent callers cannot clobber each other's additions. Each update receives the entry
        /// currently stored (read under the lock) and returns the entry to write, or null to delete it.
        /// </summary>
        public static async Task CommitTcTokenWithIndexAsync(ISignalKeyStore keys, IEnumerable<string> addedJids,
            IReadOnlyDictionary<string, Func<TcTokenEntry?, TcTokenEntry?>>? updates = null)
        {
            var queue = TokenLocks.GetValue(keys, _ => new BaileysCSharp.Core.Signal.LibSignal.AddressQueue());
            var lockIds = new SortedSet<string>(StringComparer.Ordinal) { IndexKey };
            if (updates != null) foreach (var id in updates.Keys) lockIds.Add(id);

            async Task Commit()
            {
                var write = new SignalDataSet();
                if (updates != null)
                {
                    foreach (var (id, update) in updates)
                    {
                        var current = await keys.GetOneAsync(SignalKeyTypes.TcToken, id).ConfigureAwait(false);
                        write.Set(SignalKeyTypes.TcToken, id, update(current));
                    }
                }

                await AddMergedIndexAsync(keys, write, addedJids).ConfigureAwait(false);
                await keys.SetAsync(write).ConfigureAwait(false);
            }

            // nested in fixed order (the set is sorted), so two callers with overlapping records cannot deadlock
            Func<Task> work = Commit;
            foreach (var id in lockIds.Reverse())
            {
                var inner = work;
                var lockId = id;
                work = () => queue.RunAsync("tctoken:" + lockId, inner);
            }

            await work().ConfigureAwait(false);
        }

        /// <summary>Baileys <c>resolveTcTokenJid</c>: the LID of the contact when mapped (WA Web stores under the LID), else the jid itself.</summary>
        public static async Task<string> ResolveTcTokenJidAsync(string jid, Func<string, Task<string?>> getLidForPn)
        {
            if (JidUtils.IsLidUser(jid)) return jid;
            var lid = await getLidForPn(jid).ConfigureAwait(false);
            return lid ?? jid;
        }

        /// <summary>Baileys <c>resolveIssuanceJid</c>: where to issue our token, per AB prop 14303 (<paramref name="issueToLid"/>).</summary>
        public static async Task<string> ResolveIssuanceJidAsync(string jid, bool issueToLid, Func<string, Task<string?>> getLidForPn, Func<string, Task<string?>>? getPnForLid = null)
        {
            if (issueToLid)
            {
                if (JidUtils.IsLidUser(jid)) return jid;
                return await getLidForPn(jid).ConfigureAwait(false) ?? jid;
            }

            if (!JidUtils.IsLidUser(jid)) return jid;
            if (getPnForLid != null) return await getPnForLid(jid).ConfigureAwait(false) ?? jid;
            return jid;
        }

        /// <summary>
        /// Baileys <c>buildTcTokenFromJid</c>: <c>[&lt;tctoken t=...&gt;]</c> appended to <paramref name="baseContent"/> when a valid token is
        /// stored for the contact. An expired token is cleared (keeping <c>senderTimestamp</c>). Returns null when there is nothing to send.
        /// </summary>
        public static async Task<BinaryNode[]?> BuildTcTokenFromJidAsync(ISignalKeyStore keys, string jid, Func<string, Task<string?>> getLidForPn,
            List<BinaryNode>? baseContent = null, TimeProvider? time = null)
        {
            baseContent ??= [];
            try
            {
                var storageJid = await ResolveTcTokenJidAsync(jid, getLidForPn).ConfigureAwait(false);
                var entry = await keys.GetOneAsync(SignalKeyTypes.TcToken, storageJid).ConfigureAwait(false);

                if (entry == null || entry.Token.Length == 0 || entry.Timestamp == null || IsTcTokenExpired(entry.Timestamp, time))
                {
                    if (entry != null)
                    {
                        // keep senderTimestamp so ShouldSendNewTcToken keeps its dedupe state after dropping the unusable peer token
                        var cleared = entry.SenderTimestamp != null ? new TcTokenEntry { Token = [], SenderTimestamp = entry.SenderTimestamp } : null;
                        await keys.SetOneAsync(SignalKeyTypes.TcToken, storageJid, cleared).ConfigureAwait(false);
                    }

                    return baseContent.Count > 0 ? baseContent.ToArray() : null;
                }

                baseContent.Add(new BinaryNode("tctoken", entry.Token) { attrs = { ["t"] = entry.Timestamp } });
                return baseContent.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return baseContent.Count > 0 ? baseContent.ToArray() : null;
            }
        }

        /// <summary>What a 1:1 send needs to know about the contact's token (see <see cref="PrepareSendTokenAsync"/>).</summary>
        /// <param name="StorageJid">The id the token is stored under (the LID when mapped).</param>
        /// <param name="Entry">The stored entry (before expiry handling), if any.</param>
        /// <param name="Token">The token to attach, or null when absent or expired.</param>
        public readonly record struct SendToken(string StorageJid, TcTokenEntry? Entry, byte[]? Token);

        /// <summary>
        /// The tctoken part of Baileys <c>relayMessage</c> before the send: looks up the contact's token under its storage id and treats an
        /// expired one as missing, clearing it from the store (keeping <c>senderTimestamp</c> so the issuance dedupe survives).
        /// </summary>
        public static async Task<SendToken> PrepareSendTokenAsync(ISignalKeyStore keys, string destinationJid, Func<string, Task<string?>> getLidForPn,
            TimeProvider? time = null, ILogger? logger = null)
        {
            var tcTokenJid = await ResolveTcTokenJidAsync(destinationJid, getLidForPn).ConfigureAwait(false);
            var entry = await keys.GetOneAsync(SignalKeyTypes.TcToken, tcTokenJid).ConfigureAwait(false);
            byte[]? token = entry is { Token.Length: > 0 } ? entry.Token : null;

            if (token != null && IsTcTokenExpired(entry!.Timestamp, time))
            {
                logger?.Debug(new { jid = destinationJid, timestamp = entry.Timestamp }, "tctoken expired, clearing");
                token = null;
                try
                {
                    var cleared = entry.SenderTimestamp != null ? new TcTokenEntry { Token = [], SenderTimestamp = entry.SenderTimestamp } : null;
                    await keys.SetOneAsync(SignalKeyTypes.TcToken, tcTokenJid, cleared).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.Debug(new { jid = destinationJid, ex.Message }, "failed to persist tctoken expiry cleanup");
                }
            }

            return new SendToken(tcTokenJid, entry, token);
        }

        /// <summary>
        /// Baileys <c>storeTcTokensFromIqResult</c>: stores every <c>trusted_contact</c> token of a <c>tokens</c> child (IQ result or
        /// privacy_token notification) under <paramref name="fallbackJid"/> (the node's own jid is our device in notifications).
        /// Older or timestamp-less tokens are ignored.
        /// </summary>
        public static async Task StoreTcTokensFromIqResultAsync(BinaryNode result, string? fallbackJid, ISignalKeyStore keys,
            Func<string, Task<string?>> getLidForPn, Action<string>? onNewJidStored = null)
        {
            var tokensNode = GetBinaryNodeChild(result, "tokens");
            if (tokensNode == null) return;

            foreach (var tokenNode in GetBinaryNodeChildren(tokensNode, "token"))
            {
                if (tokenNode.getattr("type") != "trusted_contact" || tokenNode.content is not byte[] content) continue;

                var rawJid = JidUtils.JidNormalizedUser(string.IsNullOrEmpty(fallbackJid) ? tokenNode.getattr("jid") : fallbackJid);
                if (!IsRegularUser(rawJid)) continue;

                var storageJid = await ResolveTcTokenJidAsync(rawJid, getLidForPn).ConfigureAwait(false);
                var existing = await keys.GetOneAsync(SignalKeyTypes.TcToken, storageJid).ConfigureAwait(false);

                long.TryParse(existing?.Timestamp, out var existingTs);
                var incomingRaw = tokenNode.getattr("t");
                long.TryParse(incomingRaw, out var incomingTs);
                if (incomingTs == 0) continue; // timestamp-less tokens would be immediately expired
                if (existingTs > 0 && existingTs > incomingTs) continue;

                await keys.SetOneAsync(SignalKeyTypes.TcToken, storageJid, new TcTokenEntry
                {
                    Token = (byte[])content.Clone(),
                    Timestamp = incomingRaw,
                    SenderTimestamp = existing?.SenderTimestamp,
                }).ConfigureAwait(false);
                onNewJidStored?.Invoke(storageJid);
            }
        }
    }
}
