using System.Text;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Types.Messages;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys <c>PollContext</c> (process-message.ts): what is needed to decrypt a poll vote.</summary>
    public sealed record PollContext(string PollCreatorJid, string PollMsgId, byte[] PollEncKey, string VoterJid);

    /// <summary>Baileys <c>EventContext</c> (process-message.ts): what is needed to decrypt an event response.</summary>
    public sealed record EventContext(string EventCreatorJid, string EventMsgId, byte[] EventEncKey, string ResponderJid);

    /// <summary>
    /// Poll vote / event response decryption (Baileys <c>decryptPollVote</c>, <c>decryptEventResponse</c>, process-message.ts) and the
    /// <c>messages.update</c> producers that wire them into message processing.
    /// </summary>
    public static class PollEventUtils
    {
        /// <summary>Baileys <c>getKeyAuthor</c> (generics.ts).</summary>
        public static string GetKeyAuthor(MessageKey? key, string meId = "me")
        {
            if (key == null) return "";
            if (key.FromMe) return meId;
            if (!string.IsNullOrEmpty(key.ParticipantAlt)) return key.ParticipantAlt;
            if (!string.IsNullOrEmpty(key.RemoteJidAlt)) return key.RemoteJidAlt;
            if (!string.IsNullOrEmpty(key.Participant)) return key.Participant;
            return key.RemoteJid ?? "";
        }

        /// <summary>Baileys <c>decryptPollVote</c>: derives the vote key from the poll's <c>messageSecret</c> and decrypts the AES-GCM payload.</summary>
        public static Message.Types.PollVoteMessage DecryptPollVote(Message.Types.PollEncValue vote, PollContext ctx)
        {
            var decrypted = Decrypt(vote.EncPayload, vote.EncIv, ctx.PollMsgId, ctx.PollCreatorJid, ctx.VoterJid, "Poll Vote", ctx.PollEncKey);
            return Message.Types.PollVoteMessage.Parser.ParseFrom(decrypted);
        }

        /// <summary>Baileys <c>decryptEventResponse</c>.</summary>
        public static Message.Types.EventResponseMessage DecryptEventResponse(ByteString encPayload, ByteString encIv, EventContext ctx)
        {
            var decrypted = Decrypt(encPayload, encIv, ctx.EventMsgId, ctx.EventCreatorJid, ctx.ResponderJid, "Event Response", ctx.EventEncKey);
            return Message.Types.EventResponseMessage.Parser.ParseFrom(decrypted);
        }

        /// <summary>Overload taking the <c>PollEncValue</c> shape (<c>encPayload</c>/<c>encIv</c>) for event responses.</summary>
        public static Message.Types.EventResponseMessage DecryptEventResponse(Message.Types.PollEncValue response, EventContext ctx)
            => DecryptEventResponse(response.EncPayload, response.EncIv, ctx);

        private static byte[] Decrypt(ByteString? encPayload, ByteString? encIv, string msgId, string creatorJid, string actorJid, string label, byte[] encKey)
        {
            var sign = Concat(Utf8(msgId), Utf8(creatorJid), Utf8(actorJid), Utf8(label), [1]);

            var key0 = CryptoUtils.HmacSign(encKey, new byte[32]);
            var decKey = CryptoUtils.HmacSign(sign, key0);
            var aad = Utf8($"{msgId}\u0000{actorJid}");

            return CryptoUtils.DecryptAESGCM(encPayload?.ToByteArray() ?? [], decKey, encIv?.ToByteArray() ?? [], aad);
        }

        private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

        private static byte[] Concat(params byte[][] parts)
        {
            var result = new byte[parts.Sum(p => p.Length)];
            var offset = 0;
            foreach (var part in parts)
            {
                Buffer.BlockCopy(part, 0, result, offset, part.Length);
                offset += part.Length;
            }
            return result;
        }

        private sealed record JidForms(string? Lid, string? Pn);

        /// <summary>
        /// The LID and PN (user jids, no device) of whoever <paramref name="key"/> names: us when <c>fromMe</c> or when one of its jids is our own,
        /// otherwise the jids carried by the key, with the missing form filled from the LID mapping store.
        /// </summary>
        private static async Task<JidForms> ResolveFormsAsync(MessageKey key, string? meLid, string? mePn,
            Func<string, Task<string?>> getPnForLid, Func<string, Task<string?>>? getLidForPn)
        {
            if (key.FromMe) return new JidForms(meLid, mePn);

            string? lid = null, pn = null;
            var isGroupOrBroadcast = !string.IsNullOrEmpty(key.RemoteJid) && (key.RemoteJid.EndsWith("@g.us") || JidUtils.IsBroadcast(key.RemoteJid));
            foreach (var raw in new[] { key.Participant, key.ParticipantAlt, isGroupOrBroadcast ? null : key.RemoteJid, isGroupOrBroadcast ? null : key.RemoteJidAlt })
            {
                if (string.IsNullOrEmpty(raw)) continue;
                var jid = JidUtils.JidNormalizedUser(raw);
                if (JidUtils.IsLidUser(jid)) lid ??= jid;
                else if (JidUtils.IsPnUser(jid)) pn ??= jid;
            }

            if (lid != null && lid == meLid) return new JidForms(meLid, mePn ?? pn);
            if (pn != null && pn == mePn) return new JidForms(meLid ?? lid, mePn);

            if (lid != null && pn == null) pn = await NormalisedAsync(getPnForLid, lid).ConfigureAwait(false);
            else if (pn != null && lid == null && getLidForPn != null) lid = await NormalisedAsync(getLidForPn, pn).ConfigureAwait(false);
            return new JidForms(lid, pn);
        }

        private static async Task<string?> NormalisedAsync(Func<string, Task<string?>> lookup, string jid)
        {
            try
            {
                var found = await lookup(jid).ConfigureAwait(false);
                return string.IsNullOrEmpty(found) ? null : JidUtils.JidNormalizedUser(found);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        /// <summary>
        /// Ordered, de-duplicated (creatorJid, actorJid) candidates. First the pair in the addressing of the vote/response message itself
        /// (LID+LID in a LID chat), then the other namespace's pair, then the mixed pairs, then the Baileys-style pair (creator mapped to PN,
        /// actor via <see cref="GetKeyAuthor"/>).
        /// </summary>
        internal static async Task<List<(string Creator, string Actor)>> BuildCandidatesAsync(WebMessageInfo message, MessageKey creationMsgKey, string meId, string? meLid,
            Func<string, Task<string?>> getPnForLid, Func<string, Task<string?>>? getLidForPn)
        {
            var meIdNormalised = JidUtils.JidNormalizedUser(meId);
            var mePn = JidUtils.IsPnUser(meIdNormalised) ? meIdNormalised : null;
            var meLidNormalised = string.IsNullOrEmpty(meLid) ? null : JidUtils.JidNormalizedUser(meLid);
            if (meLidNormalised == null && JidUtils.IsLidUser(meIdNormalised)) meLidNormalised = meIdNormalised;
            if (meLidNormalised != null && mePn == null && getPnForLid != null) mePn = await NormalisedAsync(getPnForLid, meLidNormalised).ConfigureAwait(false);

            var actor = await ResolveFormsAsync(message.Key, meLidNormalised, mePn, getPnForLid, getLidForPn).ConfigureAwait(false);
            var creator = await ResolveFormsAsync(creationMsgKey, meLidNormalised, mePn, getPnForLid, getLidForPn).ConfigureAwait(false);

            var addressing = message.Key.FromMe ? null : (!string.IsNullOrEmpty(message.Key.Participant) ? message.Key.Participant : message.Key.RemoteJid);
            var lidFirst = addressing != null ? JidUtils.IsLidUser(addressing) : meLidNormalised != null && mePn == null;

            var candidates = new List<(string, string)>();
            void Add(string? c, string? a)
            {
                if (string.IsNullOrEmpty(c) || string.IsNullOrEmpty(a)) return;
                if (!candidates.Contains((c, a))) candidates.Add((c, a));
            }

            if (lidFirst)
            {
                Add(creator.Lid, actor.Lid); Add(creator.Pn, actor.Pn);
                Add(creator.Lid, actor.Pn); Add(creator.Pn, actor.Lid);
            }
            else
            {
                Add(creator.Pn, actor.Pn); Add(creator.Lid, actor.Lid);
                Add(creator.Pn, actor.Lid); Add(creator.Lid, actor.Pn);
            }

            // Baileys-style pair
            var creatorKey = !string.IsNullOrEmpty(creationMsgKey.Participant) ? creationMsgKey.Participant : creationMsgKey.RemoteJid ?? "";
            var creatorPn = JidUtils.IsLidUser(creatorKey) ? await NormalisedAsync(getPnForLid, creatorKey).ConfigureAwait(false) : creatorKey;
            var baileysCreator = GetKeyAuthor(new MessageKey { RemoteJid = JidUtils.JidNormalizedUser(creatorPn ?? ""), FromMe = meIdNormalised == creatorPn }, meIdNormalised);
            var baileysActor = JidUtils.JidNormalizedUser(GetKeyAuthor(message.Key, meIdNormalised));
            Add(baileysCreator, baileysActor);
            return candidates;
        }

        private static T? TryDecrypt<T>(List<(string Creator, string Actor)> candidates, Func<string, string, T> decrypt, DefaultLogger? logger, string what) where T : class
        {
            Exception? last = null;
            foreach (var (creator, actor) in candidates)
            {
                try
                {
                    var result = decrypt(creator, actor);
                    logger?.Debug(new { creator, actor }, $"{what} decrypted with jid pair");
                    return result;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    last = ex;
                }
            }
            if (last != null) throw last;
            throw new InvalidOperationException($"no jid candidates for {what}");
        }

        /// <summary>
        /// Baileys <c>processMessage</c> <c>encEventResponseMessage</c> branch: fetches the event creation message via <paramref name="getMessage"/>,
        /// decrypts the response and emits <c>messages.update</c> with <c>eventResponses</c> on the creation message. The signing jids are not
        /// authoritative, so every plausible (creator, responder) pair is tried (see <see cref="BuildCandidatesAsync"/>).
        /// </summary>
        internal static async Task ProcessEventResponseAsync(WebMessageInfo message, Message.Types.EncEventResponseMessage encEventResponse, string meId,
            Func<MessageKey, Task<Message?>>? getMessage, Func<string, Task<string?>> getPnForLid, EventEmitter ev, DefaultLogger? logger,
            string? meLid = null, Func<string, Task<string?>>? getLidForPn = null)
        {
            var creationMsgKey = encEventResponse.EventCreationMessageKey;
            if (creationMsgKey == null) return;

            // we need to fetch the event creation message to get the event enc key
            var eventMsg = getMessage != null ? await getMessage(creationMsgKey).ConfigureAwait(false) : null;
            if (eventMsg == null)
            {
                logger?.Warn(new { creationMsgKey }, "event creation message not found, cannot decrypt response");
                return;
            }

            try
            {
                var eventEncKey = eventMsg.MessageContextInfo?.MessageSecret;

                if (eventEncKey == null || eventEncKey.IsEmpty)
                {
                    logger?.Warn(new { creationMsgKey }, "event response: missing messageSecret for decryption");
                    return;
                }

                var candidates = await BuildCandidatesAsync(message, creationMsgKey, meId, meLid, getPnForLid, getLidForPn).ConfigureAwait(false);
                var keyBytes = eventEncKey.ToByteArray();
                var responseMsg = TryDecrypt(candidates,
                    (creator, actor) => DecryptEventResponse(encEventResponse.EncPayload, encEventResponse.EncIv, new EventContext(creator, creationMsgKey.Id, keyBytes, actor)),
                    logger, "event response")!;

                var eventResponse = new EventResponse
                {
                    EventResponseMessageKey = message.Key,
                    TimestampMs = responseMsg.TimestampMs,
                    EventResponseMessage = responseMsg,
                };

                ev.Emit(BaileysEvents.MessagesUpdate, new List<MessageUpdate>
                {
                    new MessageUpdate { Key = creationMsgKey, Update = new MessageUpdateModel { EventResponses = [eventResponse] } },
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, creationMsgKey }, "failed to decrypt event response");
            }
        }

        /// <summary>
        /// Baileys' (disabled upstream, kept for parity with the v6 behaviour) <c>pollUpdateMessage</c> branch: fetches the poll creation
        /// message, decrypts the vote and emits <c>messages.update</c> with <c>pollUpdates</c> on the creation message. Every plausible
        /// (creator, voter) jid pair is tried (see <see cref="BuildCandidatesAsync"/>).
        /// </summary>
        internal static async Task ProcessPollUpdateAsync(WebMessageInfo message, Message.Types.PollUpdateMessage pollUpdate, string meId,
            Func<MessageKey, Task<Message?>>? getMessage, Func<string, Task<string?>> getPnForLid, EventEmitter ev, DefaultLogger? logger,
            string? meLid = null, Func<string, Task<string?>>? getLidForPn = null)
        {
            var creationMsgKey = pollUpdate.PollCreationMessageKey;
            if (creationMsgKey == null) return;

            // we need to fetch the poll creation message to get the poll enc key
            var pollMsg = getMessage != null ? await getMessage(creationMsgKey).ConfigureAwait(false) : null;
            if (pollMsg == null)
            {
                logger?.Warn(new { creationMsgKey }, "poll creation message not found, cannot decrypt update");
                return;
            }

            try
            {
                var pollEncKey = pollMsg.MessageContextInfo?.MessageSecret;

                if (pollEncKey == null || pollEncKey.IsEmpty)
                {
                    logger?.Warn(new { creationMsgKey }, "poll update: missing messageSecret for decryption");
                    return;
                }

                var candidates = await BuildCandidatesAsync(message, creationMsgKey, meId, meLid, getPnForLid, getLidForPn).ConfigureAwait(false);
                var keyBytes = pollEncKey.ToByteArray();
                var voteMsg = TryDecrypt(candidates,
                    (creator, voter) => DecryptPollVote(pollUpdate.Vote, new PollContext(creator, creationMsgKey.Id, keyBytes, voter)),
                    logger, "poll vote")!;
                var update = new PollUpdate
                {
                    PollUpdateMessageKey = message.Key,
                    Vote = voteMsg,
                    SenderTimestampMs = pollUpdate.SenderTimestampMs,
                };

                ev.Emit(BaileysEvents.MessagesUpdate, new List<MessageUpdate>
                {
                    new MessageUpdate { Key = creationMsgKey, Update = new MessageUpdateModel { PollUpdates = [update] } },
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message, creationMsgKey }, "failed to decrypt poll vote");
            }
        }

        /// <summary>Baileys <c>updateMessageWithPollUpdate</c> (messages.ts): one vote per author, a vote without options retracts it.</summary>
        public static void UpdateMessageWithPollUpdate(WebMessageInfo msg, PollUpdate update)
        {
            var authorId = GetKeyAuthor(update.PollUpdateMessageKey);
            var kept = msg.PollUpdates.Where(r => GetKeyAuthor(r.PollUpdateMessageKey) != authorId).ToList();
            if (update.Vote?.SelectedOptions.Count > 0) kept.Add(update);
            msg.PollUpdates.Clear();
            msg.PollUpdates.AddRange(kept);
        }

        /// <summary>Baileys <c>updateMessageWithEventResponse</c> (messages.ts): one response per author.</summary>
        public static void UpdateMessageWithEventResponse(WebMessageInfo msg, EventResponse update)
        {
            var authorId = GetKeyAuthor(update.EventResponseMessageKey);
            var kept = msg.EventResponses.Where(r => GetKeyAuthor(r.EventResponseMessageKey) != authorId).ToList();
            kept.Add(update);
            msg.EventResponses.Clear();
            msg.EventResponses.AddRange(kept);
        }
    }
}
