using System.Reflection;
using System.Text;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Chats;
using Proto;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>MessageSecretStore</c>: keeps the <c>messageSecret</c> of messages the library sends, receives and syncs in the auth key store under
    /// the <c>message-secret</c> type, so addons to those messages (poll votes, event responses, encrypted reactions and comments, edits, bot replies)
    /// decrypt without the application's <c>GetMessage</c>.
    /// <para>
    /// Writes are synchronous in memory and batched to the key store on a background task, outside any key store transaction. Storage errors are
    /// logged and never reach message processing.
    /// </para>
    /// <para>
    /// Retention follows WhatsApp Web, which keeps a message's secret on the message itself and loses it when the message goes. A secret is deleted
    /// when its message is revoked or deleted for me, and when its chat is cleared or deleted (up to the range the action covers). Secrets of
    /// disappearing messages and statuses are deleted on the first lookup after the message would have expired. There is no age limit otherwise.
    /// </para>
    /// </summary>
    public sealed class MessageSecretStore : IDisposable
    {
        /// <summary>Records written to the key store in one <c>set</c> call.</summary>
        private const int WriteChunkSize = 500;

        /// <summary>Secrets kept in memory so recent parents resolve without a key store read.</summary>
        private const int RecentSecretsSize = 1024;

        /// <summary>First and longest wait before retrying key store writes or deletes that failed.</summary>
        private static readonly TimeSpan RetryMin = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan RetryMax = TimeSpan.FromSeconds(60);

        /// <summary>WhatsApp Web deletes status messages, and with them their secrets, 24 hours after they were posted.</summary>
        private const long StatusLifetimeSeconds = 24 * 60 * 60;

        private readonly ISignalKeyStore keys;
        private readonly Func<string?> getMeId;
        private readonly ILogger? logger;
        private readonly Func<string, Task<string?>>? getPnForLid;
        private readonly Func<string, Task<string?>>? getLidForPn;
        private readonly TimeProvider time;

        // in-memory state, guarded by `sync`
        private readonly object sync = new();
        private readonly Lru recent = new(RecentSecretsSize);
        private Dictionary<string, MessageSecretRecord> pending = new();
        /// <summary>records taken from <c>pending</c> by the running flush, readable until their write is done</summary>
        private readonly Dictionary<string, MessageSecretRecord> inFlight = new();
        /// <summary>ids whose key store delete failed; retried with the next flush unless a newer record replaced them</summary>
        private readonly HashSet<string> failedDeletes = new();
        /// <summary>bumped on every delete, so a key store read that raced one is neither cached nor returned</summary>
        private int deletes;
        private bool flushScheduled;
        private ITimer? retryTimer;
        private TimeSpan retryDelay = RetryMin;
        private bool closed;

        /// <summary>chat id prefixes waiting for deletion, with the range end or null for the whole chat</summary>
        private Dictionary<string, long?> chatDeletes = new();
        private Task? chatDeleteRun;

        // key store writes and deletes run one at a time, so a delete is never overtaken by an older write
        private readonly object serialGate = new();
        private Task writes = Task.CompletedTask;

        /// <param name="keys">the auth key store (it must know the <c>message-secret</c> type)</param>
        /// <param name="getMeId">our own PN id; messages we sent are keyed by it</param>
        /// <param name="getPnForLid">resolves LID/PN alternates, so deletes also reach records stored under the other form</param>
        public MessageSecretStore(ISignalKeyStore keys, Func<string?> getMeId, ILogger? logger = null,
            Func<string, Task<string?>>? getPnForLid = null, Func<string, Task<string?>>? getLidForPn = null, TimeProvider? timeProvider = null)
        {
            this.keys = keys;
            this.getMeId = getMeId;
            this.logger = logger;
            this.getPnForLid = getPnForLid;
            this.getLidForPn = getLidForPn;
            time = timeProvider ?? TimeProvider.System;
        }

        private long NowSeconds => time.GetUtcNow().ToUnixTimeSeconds();

        /// <summary>
        /// Escapes the id separator and every character a bundled or file-based key store may rewrite: <c>:</c> <c>/</c> <c>\</c>, Windows-reserved
        /// file name characters, control characters and <c>%</c> itself.
        /// </summary>
        private static string EscapeIdPart(string part)
        {
            StringBuilder? sb = null;
            for (var i = 0; i < part.Length; i++)
            {
                var c = part[i];
                if (c is '%' or '_' or ':' or '/' or '\\' or '<' or '>' or '"' or '|' or '?' or '*' || c <= 0x1f)
                {
                    sb ??= new StringBuilder(part, 0, i, part.Length + 8);
                    sb.Append('%').Append(((int)c).ToString("x2"));
                }
                else sb?.Append(c);
            }

            return sb?.ToString() ?? part;
        }

        private static readonly Lazy<(PropertyInfo Outer, PropertyInfo Context)[]> ContextInfoProperties = new(() =>
            typeof(Message).GetProperties()
                .Where(p => typeof(Google.Protobuf.IMessage).IsAssignableFrom(p.PropertyType) && p.PropertyType != typeof(Message))
                .Select(p => (Outer: p, Context: p.PropertyType.GetProperty("ContextInfo")))
                .Where(p => p.Context != null && p.Context.PropertyType == typeof(ContextInfo))
                .Select(p => (p.Outer, p.Context!))
                .ToArray());

        /// <summary>Disappearing-message timer of a message in seconds, from its context info (Baileys <c>getEphemeralExpiration</c>).</summary>
        public static long GetEphemeralExpiration(Message? message)
        {
            var content = MessageUtil.NormalizeMessageContent(message);
            if (content == null) return 0;
            foreach (var (outer, context) in ContextInfoProperties.Value)
            {
                var inner = outer.GetValue(content);
                if (inner == null) continue;
                var info = (ContextInfo?)context.GetValue(inner);
                if (info != null) return info.Expiration;
            }

            return 0;
        }

        /// <summary>
        /// When WhatsApp Web would delete the message, and so its secret: 24 hours after posting for a status, after the disappearing-message timer
        /// for a message in a disappearing chat, never otherwise.
        /// </summary>
        private static long? GetExpiry(MessageKey key, long? timestampS, long? ephemeralS)
        {
            if (timestampS is not > 0) return null;
            if (!string.IsNullOrEmpty(key.RemoteJid) && IsJidStatusBroadcast(key.RemoteJid)) return timestampS + StatusLifetimeSeconds;
            return ephemeralS is > 0 ? timestampS + ephemeralS : null;
        }

        /// <summary>
        /// Key store id of the <c>message-secret</c> record for a message: chat, sender and message id, joined with <c>_</c>. Chat and sender are user
        /// JIDs without device; for messages we sent the sender is our own PN user. Lookups by the LID/PN alternate of the chat or sender produce a
        /// different id, so callers try both forms. Returns null when the key is incomplete, or when it is ours and <paramref name="meId"/> is not known.
        /// </summary>
        public static string? GetKeyId(MessageKey key, string? meId)
        {
            if (string.IsNullOrEmpty(key.Id) || string.IsNullOrEmpty(key.RemoteJid)) return null;
            var chat = MessageAddon.ToPlainUserJid(key.RemoteJid);
            var senderJid = key.FromMe ? meId : (!string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid);
            var sender = string.IsNullOrEmpty(senderJid) ? "" : MessageAddon.ToPlainUserJid(senderJid);
            if (chat.Length == 0 || sender.Length == 0) return null;
            return string.Join('_', EscapeIdPart(chat), EscapeIdPart(sender), EscapeIdPart(key.Id));
        }

        /// <summary>Stores the secret of one message, if it carries one. Never throws.</summary>
        public void Remember(MessageKey key, Message? message, long? timestampS = null, long? ephemeralS = null)
        {
            try
            {
                if (string.IsNullOrEmpty(key.RemoteJid) || IsJidNewsletter(key.RemoteJid)) return;
                var secret = MessageAddon.GetMessageSecret(message);
                if (secret?.Length != 32) return;
                var id = GetKeyId(key, getMeId());
                if (id == null) return;
                ephemeralS ??= GetEphemeralExpiration(message);

                lock (sync)
                {
                    var existing = recent.Get(id) ?? Pending(id);
                    var sameSecret = existing != null && existing.Secret.AsSpan().SequenceEqual(secret);
                    var record = new MessageSecretRecord { Secret = (byte[])secret.Clone() };
                    // a later pass of the same message may add the send time or expiry the first one lacked
                    var ts = timestampS is > 0 ? timestampS : (sameSecret ? existing!.TimestampS : null);
                    if (ts is > 0) record.TimestampS = ts;
                    var expiresAt = GetExpiry(key, ts, ephemeralS) ?? (sameSecret ? existing!.ExpiresAtS : null);
                    if (expiresAt is > 0) record.ExpiresAtS = expiresAt;
                    // the same message often passes twice: once when sent and again as our own upsert
                    if (sameSecret && existing!.TimestampS == record.TimestampS && existing.ExpiresAtS == record.ExpiresAtS) return;

                    // a newer record replaces a delete that is still waiting for a retry
                    failedDeletes.Remove(id);
                    recent.Set(id, record);
                    pending[id] = record;
                }

                ScheduleFlush();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, key }, "failed to queue message secret");
            }
        }

        private MessageSecretRecord? Pending(string id)
            => pending.TryGetValue(id, out var p) ? p : inFlight.TryGetValue(id, out var f) ? f : null;

        /// <summary>Stores the secrets of received or synced messages. Never throws.</summary>
        public void RememberMessages(IEnumerable<WebMessageInfo> messages)
        {
            foreach (var msg in messages)
            {
                long? ts = msg.HasMessageTimestamp ? (long)msg.MessageTimestamp : null;
                var ephemeral = msg.HasEphemeralDuration && msg.EphemeralDuration > 0 ? msg.EphemeralDuration : GetEphemeralExpiration(msg.Message);
                Remember(msg.Key, msg.Message, ts is > 0 ? ts : null, ephemeral);
            }
        }

        /// <summary>The stored parent for a message key, from memory or the key store. Never throws.</summary>
        public async Task<MessageAddonParent?> GetAsync(MessageKey key)
        {
            try
            {
                var id = GetKeyId(key, getMeId());
                if (id == null) return null;
                MessageSecretRecord? record;
                int deletesBefore;
                lock (sync)
                {
                    if (failedDeletes.Contains(id)) return null;
                    record = recent.Get(id) ?? Pending(id);
                    deletesBefore = deletes;
                }

                if (record == null)
                {
                    var stored = await keys.GetOneAsync(SignalKeyTypes.MessageSecret, id).ConfigureAwait(false);
                    // a record stored meanwhile wins; after a delete during the read, the read may be stale
                    lock (sync)
                    {
                        record = recent.Get(id) ?? (pending.TryGetValue(id, out var p) ? p : null);
                        if (record == null && deletesBefore == deletes && stored != null)
                        {
                            record = stored;
                            recent.Set(id, stored);
                        }
                    }

                    if (record == null) return null;
                }

                if (record.ExpiresAtS is > 0 && record.ExpiresAtS <= NowSeconds)
                {
                    Drop([id]);
                    return null;
                }

                return record.Secret.Length == 32 ? new MessageAddonParent(record.Secret, record.TimestampS) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, key }, "failed to read stored message secret");
                return null;
            }
        }

        /// <summary>
        /// Writes queued secrets to the key store now, and retries deletes that failed. Secrets whose write failed stay queued, and a retry is
        /// scheduled with a growing delay while anything is left. Never throws.
        /// </summary>
        public Task FlushAsync() => Serial(async () =>
        {
            bool hasFailedDeletes;
            List<string> failedIds;
            lock (sync)
            {
                hasFailedDeletes = failedDeletes.Count > 0;
                failedIds = failedDeletes.ToList();
            }

            if (hasFailedDeletes)
            {
                try
                {
                    await DeleteNow(failedIds).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.Warn(new { ex.Message }, "failed to retry message secret deletes");
                }
            }

            var failed = new Dictionary<string, MessageSecretRecord>();
            // the last record written for each id, so a failed older write is not retried over a newer one
            var attempted = new Dictionary<string, MessageSecretRecord>();
            try
            {
                while (true)
                {
                    List<KeyValuePair<string, MessageSecretRecord>> entries;
                    lock (sync)
                    {
                        if (pending.Count == 0) break;
                        entries = pending.ToList();
                        pending = new Dictionary<string, MessageSecretRecord>();
                        foreach (var (id, record) in entries)
                        {
                            inFlight[id] = record;
                            attempted[id] = record;
                        }
                    }

                    for (var i = 0; i < entries.Count; i += WriteChunkSize)
                    {
                        var slice = entries.Skip(i).Take(WriteChunkSize).ToList();
                        if (!await Write(slice).ConfigureAwait(false))
                            foreach (var (id, record) in slice) failed[id] = record;
                    }
                }

                // requeued after the loop, so a failing store is not retried in a tight loop
                lock (sync)
                {
                    foreach (var (id, record) in failed)
                    {
                        if (ReferenceEquals(attempted[id], record) && !pending.ContainsKey(id)) pending[id] = record;
                    }
                }
            }
            finally
            {
                lock (sync) inFlight.Clear();
            }

            bool more;
            lock (sync) more = pending.Count > 0 || failedDeletes.Count > 0;
            if (more) ScheduleRetry();
            else
            {
                lock (sync)
                {
                    retryTimer?.Dispose();
                    retryTimer = null;
                    retryDelay = RetryMin;
                }
            }

            return true;
        });

        /// <summary>One key store write. Returns false when it failed.</summary>
        private async Task<bool> Write(List<KeyValuePair<string, MessageSecretRecord>> records)
        {
            try
            {
                await keys.SetAsync(new SignalDataSet().Set(SignalKeyTypes.MessageSecret, records.Select(r => new KeyValuePair<string, MessageSecretRecord?>(r.Key, r.Value)))).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, count = records.Count }, "failed to store message secrets");
                return false;
            }
        }

        /// <summary>Stops retrying failed writes, e.g. when the socket ends. Queued writes still go out with a flush.</summary>
        public void Close()
        {
            lock (sync)
            {
                closed = true;
                retryTimer?.Dispose();
                retryTimer = null;
            }
        }

        /// <summary>Resumes retrying failed writes after <see cref="Close"/> (the C# socket object can connect again).</summary>
        public void Reopen()
        {
            bool retry;
            lock (sync)
            {
                closed = false;
                retry = pending.Count > 0 || failedDeletes.Count > 0;
            }

            if (retry) ScheduleRetry();
        }

        public void Dispose() => Close();

        /// <summary>
        /// Deletes the secrets of these messages, as WhatsApp Web does when a message is revoked or deleted for me. Also deletes records stored under
        /// the LID/PN alternate of the chat or sender. A group message key without a participant deletes every sender's record with that id in the
        /// chat. Never throws.
        /// </summary>
        public Task ForgetAsync(IEnumerable<MessageKey> messageKeys)
        {
            var list = messageKeys.ToList();
            return Serial(async () =>
            {
                try
                {
                    var ids = new HashSet<string>();
                    foreach (var key in list)
                        foreach (var id in await IdsOf(key).ConfigureAwait(false)) ids.Add(id);

                    await DeleteNow(ids.ToList()).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.Warn(new { ex.Message }, "failed to delete message secrets");
                }

                return true;
            });
        }

        /// <summary>
        /// Deletes the secrets of a chat, as WhatsApp Web does when a chat is cleared or deleted. With <paramref name="untilS"/>, only messages sent at
        /// or before that time are affected, like the action's message range; records without a send time are deleted too. Needs a listing key store to
        /// reach records that are no longer in memory (see <see cref="IListableSignalKeyStore"/>). Never throws.
        /// </summary>
        public Task ForgetChatAsync(string jid, long? untilS = null)
        {
            return DetachedTask.Run(async () =>
            {
                try
                {
                    foreach (var chat in await Forms(jid).ConfigureAwait(false))
                    {
                        var prefix = EscapeIdPart(chat) + "_";
                        lock (sync)
                        {
                            // a delete of the whole chat wins over a range, a later range end over an earlier one
                            chatDeletes.TryGetValue(prefix, out var queued);
                            var whole = untilS is not > 0 || (chatDeletes.ContainsKey(prefix) && queued == null);
                            chatDeletes[prefix] = whole ? null : Math.Max(queued ?? 0, untilS!.Value);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.Warn(new { ex.Message, jid }, "failed to queue message secret delete of chat");
                }

                // one key store scan for every chat queued meanwhile, e.g. during an initial app state sync
                Task run;
                lock (sync) run = chatDeleteRun ??= Serial(async () => { await DeleteQueuedChats().ConfigureAwait(false); return true; });
                await run.ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Applies an app state mutation that deletes messages on WhatsApp: delete for me, clear chat and delete chat. Other mutations are ignored.
        /// Never throws.
        /// </summary>
        public Task ApplySyncAction(ChatMutation mutation)
        {
            try
            {
                var action = mutation.SyncAction?.Value;
                var index = mutation.Index ?? [];
                string? At(int i) => i < index.Length ? index[i] : null;
                var type = At(0);
                var jid = At(1);
                if (string.IsNullOrEmpty(jid)) return Task.CompletedTask;

                if (action?.DeleteMessageForMeAction != null || type == "deleteMessageForMe")
                {
                    var msgId = At(2);
                    if (string.IsNullOrEmpty(msgId)) return Task.CompletedTask;
                    var participant = At(4);
                    var key = new MessageKey { RemoteJid = jid, Id = msgId, FromMe = At(3) == "1" };
                    if (!string.IsNullOrEmpty(participant) && participant != "0") key.Participant = participant;
                    return ForgetAsync([key]);
                }

                if (action?.ClearChatAction != null || type == "clearChat" || action?.DeleteChatAction != null || type == "deleteChat")
                {
                    var range = action?.ClearChatAction?.MessageRange ?? action?.DeleteChatAction?.MessageRange;
                    // same bound as the chat range check in chat-utils
                    long? until = null;
                    if (range != null)
                    {
                        var bound = range.LastMessageTimestamp != 0 ? range.LastMessageTimestamp : range.LastSystemMessageTimestamp;
                        if (bound != 0) until = bound;
                    }

                    return ForgetChatAsync(jid, until);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message }, "failed to apply sync action to message secrets");
            }

            return Task.CompletedTask;
        }

        private async Task DeleteQueuedChats()
        {
            Dictionary<string, long?> queued;
            lock (sync)
            {
                queued = chatDeletes;
                chatDeletes = new Dictionary<string, long?>();
                chatDeleteRun = null;
            }

            try
            {
                // escaped id parts never contain `_`, so the chat part ends at the first one
                static string ChatOf(string id) => id[..(id.IndexOf('_') + 1)];
                var ids = await FindIds(id => queued.ContainsKey(ChatOf(id))).ConfigureAwait(false);
                var bounded = ids.Where(id => queued[ChatOf(id)] != null).ToList();
                var records = bounded.Count > 0 ? await Read(bounded).ConfigureAwait(false) : new Dictionary<string, MessageSecretRecord?>();
                await DeleteNow(ids.Where(id =>
                {
                    var untilS = queued[ChatOf(id)];
                    records.TryGetValue(id, out var record);
                    var ts = record?.TimestampS;
                    return untilS == null || ts is not > 0 || ts <= untilS;
                }).ToList()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, chats = queued.Count }, "failed to delete message secrets of chats");
            }
        }

        /// <summary>Record ids a message key may be stored under.</summary>
        private async Task<List<string>> IdsOf(MessageKey key)
        {
            if (string.IsNullOrEmpty(key.Id) || string.IsNullOrEmpty(key.RemoteJid)) return [];
            var chats = await Forms(key.RemoteJid).ConfigureAwait(false);
            var isGroup = IsJidGroup(key.RemoteJid);
            if (isGroup && !key.FromMe && string.IsNullOrEmpty(key.Participant))
            {
                // the sender is unknown: every record with this message id in the chat
                var suffix = "_" + EscapeIdPart(key.Id);
                var prefixes = chats.Select(chat => EscapeIdPart(chat) + "_").ToList();
                return await FindIds(id => id.EndsWith(suffix, StringComparison.Ordinal) && prefixes.Any(p => id.StartsWith(p, StringComparison.Ordinal))).ConfigureAwait(false);
            }

            var meId = getMeId();
            List<string?> senders = key.FromMe ? [meId] : (await Forms(!string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid).ConfigureAwait(false)).Cast<string?>().ToList();
            var ids = new List<string>();
            foreach (var chat in chats)
            {
                foreach (var sender in senders)
                {
                    // in a 1:1 chat the other side is both chat and sender, so their forms move together
                    if (!isGroup && !key.FromMe && chat != sender) continue;
                    var id = GetKeyId(new MessageKey { RemoteJid = chat, Participant = sender ?? "", FromMe = key.FromMe, Id = key.Id }, meId);
                    if (id != null) ids.Add(id);
                }
            }

            return ids;
        }

        /// <summary>Every form of a user or chat JID: itself and its LID/PN alternate, without device.</summary>
        private async Task<List<string>> Forms(string jid)
        {
            var plain = MessageAddon.ToPlainUserJid(jid);
            if (plain.Length == 0) return [];
            string? alt = null;
            try
            {
                if (IsLidUser(plain) && getPnForLid != null) alt = await getPnForLid(plain).ConfigureAwait(false);
                else if (IsPnUser(plain) && getLidForPn != null) alt = await getLidForPn(plain).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Debug(new { ex.Message, jid }, "LID/PN lookup for message secret delete failed");
            }

            var altPlain = string.IsNullOrEmpty(alt) ? "" : MessageAddon.ToPlainUserJid(alt);
            return altPlain.Length > 0 && altPlain != plain ? [plain, altPlain] : [plain];
        }

        /// <summary>Ids in memory, queued or in the key store that match.</summary>
        private async Task<List<string>> FindIds(Func<string, bool> match)
        {
            var ids = new HashSet<string>();
            lock (sync)
            {
                foreach (var id in recent.Keys()) if (match(id)) ids.Add(id);
                foreach (var id in pending.Keys) if (match(id)) ids.Add(id);
            }

            if (keys is IListableSignalKeyStore { CanListIds: true } listable)
            {
                await foreach (var id in listable.ListIdsAsync(SignalKeyTypes.MessageSecret).ConfigureAwait(false))
                    if (match(id)) ids.Add(id);
            }
            else
            {
                logger?.Debug("key store has no listIds, only message secrets in memory are deleted");
            }

            return ids.ToList();
        }

        private async Task<Dictionary<string, MessageSecretRecord?>> Read(List<string> ids)
        {
            var result = new Dictionary<string, MessageSecretRecord?>();
            for (var i = 0; i < ids.Count; i += WriteChunkSize)
            {
                var chunk = ids.Skip(i).Take(WriteChunkSize).ToList();
                var stored = await keys.GetAsync(SignalKeyTypes.MessageSecret, chunk).ConfigureAwait(false);
                lock (sync)
                {
                    foreach (var id in chunk)
                        result[id] = (pending.TryGetValue(id, out var p) ? p : null) ?? (stored.TryGetValue(id, out var s) ? s : null) ?? recent.Get(id);
                }
            }

            return result;
        }

        /// <summary>Deletes records now. Ids whose delete failed or was not attempted are kept for a retry.</summary>
        private async Task DeleteNow(List<string> ids)
        {
            if (ids.Count == 0) return;
            lock (sync)
            {
                deletes++;
                foreach (var id in ids)
                {
                    recent.Remove(id);
                    pending.Remove(id);
                    inFlight.Remove(id);
                    failedDeletes.Remove(id);
                }
            }

            for (var i = 0; i < ids.Count; i += WriteChunkSize)
            {
                var chunk = ids.Skip(i).Take(WriteChunkSize);
                try
                {
                    await keys.SetAsync(new SignalDataSet().Set(SignalKeyTypes.MessageSecret, chunk.Select(id => new KeyValuePair<string, MessageSecretRecord?>(id, null)))).ConfigureAwait(false);
                }
                catch
                {
                    // skip ids a newer record replaced meanwhile, the write of that record wins
                    lock (sync)
                    {
                        foreach (var id in ids.Skip(i))
                            if (!recent.Contains(id) && !pending.ContainsKey(id)) failedDeletes.Add(id);
                    }

                    ScheduleRetry();
                    throw;
                }
            }

            logger?.Debug(new { count = ids.Count }, "deleted message secrets");
        }

        /// <summary>Deletes records in the background. Never throws.</summary>
        private void Drop(List<string> ids)
        {
            lock (sync)
            {
                deletes++;
                foreach (var id in ids)
                {
                    recent.Remove(id);
                    pending.Remove(id);
                    inFlight.Remove(id);
                }
            }

            _ = Serial(async () =>
            {
                try
                {
                    // an id stored again since the drop holds a newer record, which is kept
                    List<string> toDelete;
                    lock (sync) toDelete = ids.Where(id => !recent.Contains(id) && !pending.ContainsKey(id)).ToList();
                    await DeleteNow(toDelete).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.Warn(new { ex.Message }, "failed to delete expired message secrets");
                }

                return true;
            });
        }

        /// <summary>Runs <paramref name="work"/> after every earlier write or delete, outside the caller's ambient key store transaction.</summary>
        private Task<T> Serial<T>(Func<Task<T>> work)
        {
            lock (serialGate)
            {
                var previous = writes;
                Task<T> run;
                using (ExecutionContext.SuppressFlow())
                {
                    run = Task.Run(async () =>
                    {
                        try { await previous.ConfigureAwait(false); } catch { /* the previous task reports its own failure */ }
                        return await work().ConfigureAwait(false);
                    });
                }

                writes = run.ContinueWith(static _ => { }, TaskScheduler.Default);
                return run;
            }
        }

        private void ScheduleRetry()
        {
            lock (sync)
            {
                if (closed || retryTimer != null) return;
                var delay = retryDelay;
                retryDelay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryMax.Ticks));
                retryTimer = DetachedTask.CreateTimer(time, _ =>
                {
                    lock (sync)
                    {
                        retryTimer?.Dispose();
                        retryTimer = null;
                    }

                    _ = FlushAsync();
                }, delay);
            }
        }

        private void ScheduleFlush()
        {
            lock (sync)
            {
                if (flushScheduled) return;
                flushScheduled = true;
            }

            _ = DetachedTask.Run(async () =>
            {
                await Task.Yield();
                lock (sync) flushScheduled = false;
                await FlushAsync().ConfigureAwait(false);
            });
        }

        /// <summary>Minimal LRU of records; callers hold the store lock.</summary>
        private sealed class Lru
        {
            private readonly int max;
            private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, MessageSecretRecord>>> map = new();
            private readonly LinkedList<KeyValuePair<string, MessageSecretRecord>> order = new();

            public Lru(int max) => this.max = max;

            public bool Contains(string id) => map.ContainsKey(id);

            public IEnumerable<string> Keys() => map.Keys.ToList();

            public MessageSecretRecord? Get(string id)
            {
                if (!map.TryGetValue(id, out var node)) return null;
                order.Remove(node);
                order.AddFirst(node);
                return node.Value.Value;
            }

            public void Set(string id, MessageSecretRecord record)
            {
                if (map.TryGetValue(id, out var existing)) order.Remove(existing);
                var node = new LinkedListNode<KeyValuePair<string, MessageSecretRecord>>(new KeyValuePair<string, MessageSecretRecord>(id, record));
                order.AddFirst(node);
                map[id] = node;
                if (map.Count > max)
                {
                    var last = order.Last!;
                    order.RemoveLast();
                    map.Remove(last.Value.Key);
                }
            }

            public void Remove(string id)
            {
                if (!map.TryGetValue(id, out var node)) return;
                order.Remove(node);
                map.Remove(id);
            }
        }
    }
}
