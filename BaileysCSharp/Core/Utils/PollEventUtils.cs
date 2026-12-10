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
            var decrypted = Decrypt(vote.EncPayload, vote.EncIv, ctx.PollMsgId, ctx.PollCreatorJid, ctx.VoterJid, AddonUseCases.PollVote, ctx.PollEncKey);
            return Message.Types.PollVoteMessage.Parser.ParseFrom(decrypted);
        }

        /// <summary>Baileys <c>decryptEventResponse</c>.</summary>
        public static Message.Types.EventResponseMessage DecryptEventResponse(ByteString encPayload, ByteString encIv, EventContext ctx)
        {
            var decrypted = Decrypt(encPayload, encIv, ctx.EventMsgId, ctx.EventCreatorJid, ctx.ResponderJid, AddonUseCases.EventResponse, ctx.EventEncKey);
            return Message.Types.EventResponseMessage.Parser.ParseFrom(decrypted);
        }

        /// <summary>Overload taking the <c>PollEncValue</c> shape (<c>encPayload</c>/<c>encIv</c>) for event responses.</summary>
        public static Message.Types.EventResponseMessage DecryptEventResponse(Message.Types.PollEncValue response, EventContext ctx)
            => DecryptEventResponse(response.EncPayload, response.EncIv, ctx);

        private static byte[] Decrypt(ByteString? encPayload, ByteString? encIv, string msgId, string creatorJid, string actorJid, string useCase, byte[] encKey)
            => MessageSecretCrypto.DecryptAddon(encPayload?.ToByteArray() ?? [], encIv?.ToByteArray() ?? [], encKey, msgId, [new AddonJidPair(creatorJid, actorJid)], useCase).Plaintext;

        /// <summary>
        /// Baileys <c>processMessage</c> <c>encEventResponseMessage</c> branch: decrypts the response through <see cref="MessageAddon"/> (the secret
        /// comes from the message secret store, then <paramref name="getMessage"/>; every plausible LID/PN jid pair is tried) and emits
        /// <c>messages.update</c> with <c>eventResponses</c> on the creation message.
        /// </summary>
        internal static Task ProcessEventResponseAsync(WebMessageInfo message, Message.Types.EncEventResponseMessage encEventResponse, string meId,
            Func<MessageKey, Task<Message?>>? getMessage, Func<string, Task<string?>> getPnForLid, EventEmitter ev, ILogger? logger,
            string? meLid = null, Func<string, Task<string?>>? getLidForPn = null)
            => MessageAddonProcessor.ProcessAsync(message, meId, meLid, getMessage, null, getPnForLid, getLidForPn, ev, logger);

        /// <summary>
        /// Baileys <c>pollUpdateMessage</c> branch: decrypts the vote through <see cref="MessageAddon"/> and emits <c>messages.update</c> with
        /// <c>pollUpdates</c> on the creation message.
        /// </summary>
        internal static Task ProcessPollUpdateAsync(WebMessageInfo message, Message.Types.PollUpdateMessage pollUpdate, string meId,
            Func<MessageKey, Task<Message?>>? getMessage, Func<string, Task<string?>> getPnForLid, EventEmitter ev, ILogger? logger,
            string? meLid = null, Func<string, Task<string?>>? getLidForPn = null)
            => MessageAddonProcessor.ProcessAsync(message, meId, meLid, getMessage, null, getPnForLid, getLidForPn, ev, logger);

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
