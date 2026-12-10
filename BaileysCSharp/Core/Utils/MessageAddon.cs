using BaileysCSharp.Core.Logging;
using Google.Protobuf;
using Proto;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Every message that piggybacks on a parent's <c>messageContextInfo.messageSecret</c> (Baileys <c>MessageAddonKind</c>).</summary>
    public enum MessageAddonKind
    {
        PollVote,
        EncReaction,
        EncComment,
        EventResponse,
        EventEdit,
        MessageEdit,
        PollEdit,
        PollAddOption,
        BotMessage
    }

    /// <summary>Baileys <c>MessageAddonFailureReason</c>.</summary>
    public enum MessageAddonFailureReason
    {
        /// <summary>the message carries no addon this module understands</summary>
        NotAddon,
        /// <summary>missing target key, IV not 12 bytes, payload shorter than the GCM tag, or a bad msmsg envelope</summary>
        InvalidEnvelope,
        /// <summary>no lookup found the parent under its key or its LID/PN alternate</summary>
        ParentMissing,
        SecretMissing,
        SecretBadLength,
        /// <summary>no JID candidate pair authenticated</summary>
        DecryptFailed,
        /// <summary>decrypted, but the plaintext is not the expected protobuf</summary>
        DecodeFailed,
        /// <summary>decoded, but the payload breaks a WA rule (missing reaction timestamp, bad option hash, edit key mismatch)</summary>
        InvalidPayload,
        /// <summary>an edit whose author is not the parent's author</summary>
        SenderMismatch,
        /// <summary>a message edit authored more than 20 minutes after its parent</summary>
        OutsideEditWindow
    }

    /// <summary>What is known about the parent of an addon: its secret and, when known, its send time in seconds.</summary>
    public sealed record MessageAddonParent(byte[]? MessageSecret, long? TimestampS = null);

    /// <summary>The addon found in a message (Baileys <c>MessageAddonEnvelope</c>).</summary>
    public sealed record MessageAddonEnvelope(MessageAddonKind Kind, MessageKey? TargetKey, byte[]? EncPayload, byte[]? EncIv);

    /// <summary>Parsed <c>&lt;message&gt;</c> children for a <c>&lt;enc type="msmsg"&gt;</c> bot reply (Baileys <c>BotMessageInput</c>).</summary>
    public sealed class BotMessageInput
    {
        /// <summary>content of <c>&lt;enc type="msmsg"&gt;</c>: a <c>MessageSecretMessage</c> protobuf</summary>
        public required byte[] Ciphertext { get; init; }
        /// <summary>the bot that wrote the reply (stanza <c>participant</c> or <c>from</c>)</summary>
        public required string Author { get; init; }
        /// <summary><c>&lt;meta target_id&gt;</c>: our message the bot is answering</summary>
        public string? TargetId { get; init; }
        public string? TargetSenderJid { get; init; }
        public string? TargetChatJid { get; init; }
        /// <summary><c>&lt;bot edit_target_id&gt;</c></summary>
        public string? EditTargetId { get; init; }
        /// <summary><c>&lt;bot edit&gt;</c>: first, full, inner or last</summary>
        public string? EditType { get; init; }
    }

    public sealed class DecryptMessageAddonInput
    {
        /// <summary>the addon's own key, from our perspective (as it is after <c>CleanMessage</c>)</summary>
        public required MessageKey Key { get; init; }
        /// <summary>the addon content: pollUpdateMessage, encReactionMessage, secretEncryptedMessage, ...</summary>
        public Message? Message { get; init; }
        /// <summary>the addon's timestamp in seconds, for the message-edit window</summary>
        public long? MessageTimestamp { get; init; }
        /// <summary>set instead of <see cref="Message"/> for a Meta AI <c>&lt;enc type="msmsg"&gt;</c> reply</summary>
        public BotMessageInput? Bot { get; init; }
    }

    /// <summary>Baileys <c>MessageAddonDeps</c>.</summary>
    public sealed class MessageAddonDeps
    {
        /// <summary>our account, as in <c>creds.me</c></summary>
        public required string MeId { get; init; }
        public string? MeLid { get; init; }
        /// <summary>called with the parent key as received and, on a miss, with its LID/PN alternate (the <c>getMessage</c> fallback)</summary>
        public Func<MessageKey, Task<MessageAddonParent?>>? GetParent { get; init; }
        /// <summary>parents the library stored itself (see <see cref="MessageSecretStore"/>); tried with the key and its alternate before <see cref="GetParent"/></summary>
        public Func<MessageKey, Task<MessageAddonParent?>>? GetStoredParent { get; init; }
        public Func<string, Task<string?>>? GetPnForLid { get; init; }
        public Func<string, Task<string?>>? GetLidForPn { get; init; }
        public ILogger? Logger { get; init; }
    }

    /// <summary>Baileys <c>MessageAddonResult</c>: a decrypted addon, or a failure with its reason.</summary>
    public sealed class MessageAddonResult
    {
        public bool Ok { get; init; }
        public MessageAddonKind? Kind { get; init; }
        /// <summary>the parent's key, from our perspective</summary>
        public MessageKey? TargetKey { get; init; }
        public MessageAddonFailureReason Reason { get; init; }
        public Exception? Error { get; init; }

        public Message.Types.PollVoteMessage? PollVote { get; init; }
        public Message.Types.ReactionMessage? Reaction { get; init; }
        public Message.Types.EventResponseMessage? EventResponse { get; init; }
        /// <summary>the decoded message for comments, edits, poll option additions and bot replies</summary>
        public Message? Message { get; init; }

        /// <summary>the JIDs that authenticated: parent author / addon author (bot: target sender / bot)</summary>
        public string? UsedOriginal { get; init; }
        public string? UsedAddon { get; init; }
        public byte[]? Plaintext { get; init; }
    }

    /// <summary>One user in every form we know: LID, PN and the form it was given in. All without device.</summary>
    public sealed record AddonJidForms(string Stored, string? Lid = null, string? Pn = null);

    /// <summary>
    /// Baileys <c>message-addon.ts</c>: one decryption core for every message that piggybacks on a parent's
    /// <c>messageContextInfo.messageSecret</c> (WA Web <c>WAWebAddonEncryption</c>, <c>WAWebBotMessageSecret</c>).
    /// </summary>
    public static class MessageAddon
    {
        /// <summary>Default <c>message_edit_window_duration_seconds</c> WA AB prop.</summary>
        public const long MessageEditWindowSeconds = 20 * 60;

        private static readonly HashSet<MessageAddonKind> EditKinds = [MessageAddonKind.EventEdit, MessageAddonKind.MessageEdit, MessageAddonKind.PollEdit];
        private static readonly HashSet<string> BotEditTypesTargetFirst = ["inner", "last"];

        // SecretEncryptedMessage.SecretEncType (WAWebProtobufsE2E)
        private const int EventEditType = 1;
        private const int MessageEditType = 2;
        private const int PollEditType = 4;
        private const int PollAddOptionType = 5;

        private static string UseCase(MessageAddonKind kind) => kind switch
        {
            MessageAddonKind.PollVote => AddonUseCases.PollVote,
            MessageAddonKind.EncReaction => AddonUseCases.EncReaction,
            MessageAddonKind.EncComment => AddonUseCases.EncComment,
            MessageAddonKind.EventResponse => AddonUseCases.EventResponse,
            MessageAddonKind.EventEdit => AddonUseCases.EventEdit,
            MessageAddonKind.MessageEdit => AddonUseCases.MessageEdit,
            MessageAddonKind.PollEdit => AddonUseCases.PollEdit,
            MessageAddonKind.PollAddOption => AddonUseCases.PollAddOption,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        /// <summary>Finds the addon in a message, if it has one. Unknown <c>secretEncType</c> values return null.</summary>
        public static MessageAddonEnvelope? GetEnvelope(Message? message)
        {
            var content = MessageUtil.NormalizeMessageContent(message);
            if (content == null) return null;

            if (content.PollUpdateMessage is { } poll)
                return new MessageAddonEnvelope(MessageAddonKind.PollVote, poll.PollCreationMessageKey, poll.Vote?.EncPayload?.ToByteArray(), poll.Vote?.EncIv?.ToByteArray());
            if (content.EncReactionMessage is { } reaction)
                return new MessageAddonEnvelope(MessageAddonKind.EncReaction, reaction.TargetMessageKey, reaction.EncPayload?.ToByteArray(), reaction.EncIv?.ToByteArray());
            if (content.EncCommentMessage is { } comment)
                return new MessageAddonEnvelope(MessageAddonKind.EncComment, comment.TargetMessageKey, comment.EncPayload?.ToByteArray(), comment.EncIv?.ToByteArray());
            if (content.EncEventResponseMessage is { } eventResponse)
                return new MessageAddonEnvelope(MessageAddonKind.EventResponse, eventResponse.EventCreationMessageKey, eventResponse.EncPayload?.ToByteArray(), eventResponse.EncIv?.ToByteArray());
            if (content.SecretEncryptedMessage is { } secret)
            {
                MessageAddonKind? kind = (int)secret.SecretEncType switch
                {
                    EventEditType => MessageAddonKind.EventEdit,
                    MessageEditType => MessageAddonKind.MessageEdit,
                    PollEditType => MessageAddonKind.PollEdit,
                    PollAddOptionType => MessageAddonKind.PollAddOption,
                    _ => null
                };
                return kind == null ? null : new MessageAddonEnvelope(kind.Value, secret.TargetMessageKey, secret.EncPayload?.ToByteArray(), secret.EncIv?.ToByteArray());
            }

            return null;
        }

        public static MessageAddonKind? GetKind(Message? message) => GetEnvelope(message)?.Kind;

        /// <summary><c>messageContextInfo.messageSecret</c> of a stored message, looking through futureproof wrappers.</summary>
        public static byte[]? GetMessageSecret(Message? message)
        {
            var secret = message?.MessageContextInfo?.MessageSecret;
            if (secret == null || secret.IsEmpty) secret = MessageUtil.NormalizeMessageContent(message)?.MessageContextInfo?.MessageSecret;
            return secret == null || secret.IsEmpty ? null : secret.ToByteArray();
        }

        /// <summary>Baileys <c>makeAddonParentLookup</c>: adapts the socket's <c>getMessage</c> hook to <see cref="MessageAddonDeps.GetParent"/>.</summary>
        public static Func<MessageKey, Task<MessageAddonParent?>> MakeParentLookup(Func<MessageKey, Task<Message?>>? getMessage)
            => async key =>
            {
                if (getMessage == null) return null;
                var message = await getMessage(key).ConfigureAwait(false);
                return message == null ? null : new MessageAddonParent(GetMessageSecret(message));
            };

        /// <summary>
        /// JID pairs to try, in WA Web's order (<c>WAWebAddonEncryption.decryptAddOn</c>): LID/LID, PN/PN, the forms as stored, then the mixed pairs
        /// WA logs as <c>addon-asymmetric-decryption-*</c>. Remaining combinations follow so bot and hosted JIDs still get a chance.
        /// </summary>
        public static List<AddonJidPair> BuildJidCandidates(AddonJidForms original, AddonJidForms addon)
        {
            var ordered = new List<(string? O, string? A)>
            {
                (original.Lid, addon.Lid),
                (original.Pn, addon.Pn),
                (original.Stored, addon.Stored),
                (original.Lid, addon.Pn),
                (original.Pn, addon.Lid)
            };
            foreach (var o in new[] { original.Lid, original.Pn, original.Stored })
                foreach (var a in new[] { addon.Lid, addon.Pn, addon.Stored })
                    ordered.Add((o, a));

            var seen = new HashSet<(string, string)>();
            var pairs = new List<AddonJidPair>();
            foreach (var (o, a) in ordered)
            {
                if (string.IsNullOrEmpty(o) || string.IsNullOrEmpty(a)) continue;
                if (seen.Add((o, a))) pairs.Add(new AddonJidPair(o, a));
            }

            return pairs;
        }

        /// <summary><c>widToUserJid</c>: drop device and agent; hosted domains map onto their plain LID/PN server.</summary>
        internal static string ToPlainUserJid(string? jid)
        {
            var decoded = JidDecode(jid);
            if (decoded == null) return "";
            if (IsHostedLidUser(jid)) return JidEncode(decoded.User, "lid");
            if (IsHostedPnUser(jid)) return JidEncode(decoded.User, "s.whatsapp.net");
            return JidNormalizedUser(jid);
        }

        /// <summary>Resolves users into all their forms, caching lookups and seeding from known pairs.</summary>
        private sealed class JidFormResolver
        {
            private readonly Dictionary<string, string> alternates = new();
            private readonly MessageAddonDeps deps;

            public JidFormResolver(MessageAddonDeps deps, IEnumerable<(string? A, string? B)> knownPairs)
            {
                this.deps = deps;
                foreach (var (a, b) in knownPairs)
                {
                    if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) continue;
                    var plainA = ToPlainUserJid(a);
                    var plainB = ToPlainUserJid(b);
                    if (plainA.Length > 0 && plainB.Length > 0 && plainA != plainB)
                    {
                        alternates[plainA] = plainB;
                        alternates[plainB] = plainA;
                    }
                }
            }

            public AddonJidForms Me()
            {
                var pn = ToPlainUserJid(deps.MeId);
                var lid = string.IsNullOrEmpty(deps.MeLid) ? null : ToPlainUserJid(deps.MeLid);
                return new AddonJidForms(pn, lid, pn);
            }

            public bool IsMe(string jid)
                => AreJidsSameUser(jid, deps.MeId) || (!string.IsNullOrEmpty(deps.MeLid) && AreJidsSameUser(jid, deps.MeLid));

            public async Task<string?> Alternate(string plain)
            {
                if (alternates.TryGetValue(plain, out var known)) return known;
                string? found = null;
                try
                {
                    if (IsLidUser(plain) && deps.GetPnForLid != null) found = await deps.GetPnForLid(plain).ConfigureAwait(false);
                    else if (IsPnUser(plain) && deps.GetLidForPn != null) found = await deps.GetLidForPn(plain).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    deps.Logger?.Debug(new { ex.Message, jid = plain }, "addon: LID/PN lookup failed");
                }

                var alt = string.IsNullOrEmpty(found) ? null : ToPlainUserJid(found);
                if (!string.IsNullOrEmpty(alt))
                {
                    alternates[plain] = alt;
                    alternates[alt] = plain;
                }

                return string.IsNullOrEmpty(alt) ? null : alt;
            }

            public async Task<AddonJidForms> Forms(string jid)
            {
                if (IsMe(jid)) return Me();

                var stored = JidNormalizedUser(jid);
                var plain = ToPlainUserJid(jid);
                if (IsLidUser(plain)) return new AddonJidForms(stored, plain, await Alternate(plain).ConfigureAwait(false));
                if (IsPnUser(plain)) return new AddonJidForms(stored, await Alternate(plain).ConfigureAwait(false), plain);
                return new AddonJidForms(stored);
            }
        }

        /// <summary>Proves two forms belong to one user; unresolvable mixed forms do not count as the same.</summary>
        private static bool IsSameUser(AddonJidForms a, AddonJidForms b)
            => (!string.IsNullOrEmpty(a.Lid) && a.Lid == b.Lid) || (!string.IsNullOrEmpty(a.Pn) && a.Pn == b.Pn) || a.Stored == b.Stored;

        private static MessageAddonResult Fail(MessageAddonFailureReason reason, MessageAddonKind? kind = null, MessageKey? targetKey = null, Exception? error = null)
            => new() { Ok = false, Reason = reason, Kind = kind, TargetKey = targetKey, Error = error };

        private static async Task<MessageAddonParent?> LookupParent(MessageKey targetKey, MessageAddonDeps deps, JidFormResolver resolver)
        {
            async Task<MessageAddonParent?> Get(Func<MessageKey, Task<MessageAddonParent?>> lookup, MessageKey key)
            {
                try
                {
                    return await lookup(key).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    deps.Logger?.Warn(new { ex.Message, key }, "addon: parent lookup failed");
                    return null;
                }
            }

            // WA looks the parent up by key and by its LID/PN alternate key (WAWebDBProcessOrphansForNewMsg)
            var altResolved = false;
            MessageKey? altKey = null;
            async Task<MessageKey?> GetAltKey()
            {
                if (!altResolved)
                {
                    var isGroup = IsJidGroup(targetKey.RemoteJid);
                    var jid = isGroup ? targetKey.Participant : targetKey.RemoteJid;
                    var plain = string.IsNullOrEmpty(jid) ? "" : ToPlainUserJid(jid);
                    var alt = plain.Length > 0 ? await resolver.Alternate(plain).ConfigureAwait(false) : null;
                    if (alt != null)
                    {
                        altKey = targetKey.CloneWithExtras();
                        if (isGroup) altKey.Participant = alt;
                        else altKey.RemoteJid = alt;
                    }

                    altResolved = true;
                }

                return altKey;
            }

            if (deps.GetStoredParent != null)
            {
                var stored = await Get(deps.GetStoredParent, targetKey).ConfigureAwait(false);
                if (stored?.MessageSecret != null) return stored;

                var alt = await GetAltKey().ConfigureAwait(false);
                var storedAlt = alt != null ? await Get(deps.GetStoredParent, alt).ConfigureAwait(false) : null;
                if (storedAlt?.MessageSecret != null) return storedAlt;
            }

            if (deps.GetParent == null) return null;
            var primary = await Get(deps.GetParent, targetKey).ConfigureAwait(false);
            if (primary?.MessageSecret != null) return primary;

            var altKey2 = await GetAltKey().ConfigureAwait(false);
            var secondary = altKey2 != null ? await Get(deps.GetParent, altKey2).ConfigureAwait(false) : null;
            return secondary?.MessageSecret != null ? secondary : (primary ?? secondary);
        }

        /// <summary>
        /// Decrypts an addon that uses a message secret: poll votes, encrypted reactions and comments, event responses, secret-encrypted event,
        /// message and poll edits, poll option additions, and Meta AI <c>msmsg</c> replies. Failures carry a reason.
        /// </summary>
        public static async Task<MessageAddonResult> DecryptAsync(DecryptMessageAddonInput input, MessageAddonDeps deps)
        {
            if (input.Bot != null) return await DecryptBotMessage(input, input.Bot, deps).ConfigureAwait(false);

            var envelope = GetEnvelope(input.Message);
            if (envelope == null) return Fail(MessageAddonFailureReason.NotAddon);

            var kind = envelope.Kind;
            var targetKey = envelope.TargetKey;
            if (targetKey == null || string.IsNullOrEmpty(targetKey.Id) || string.IsNullOrEmpty(targetKey.RemoteJid))
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind);

            var encIv = envelope.EncIv;
            var encPayload = envelope.EncPayload;
            if (encIv?.Length != 12 || encPayload == null || encPayload.Length < 16)
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind, targetKey);

            var key = input.Key;
            var resolver = new JidFormResolver(deps, [
                (key.Participant, key.ParticipantAlt),
                (key.RemoteJid, key.RemoteJidAlt),
                (deps.MeId, deps.MeLid)
            ]);

            var addonAuthor = key.FromMe ? deps.MeId : (!string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid);
            var originalAuthor = targetKey.FromMe ? deps.MeId : (!string.IsNullOrEmpty(targetKey.Participant) ? targetKey.Participant : targetKey.RemoteJid);
            if (string.IsNullOrEmpty(addonAuthor) || string.IsNullOrEmpty(originalAuthor))
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind, targetKey);

            var addonForms = await resolver.Forms(addonAuthor).ConfigureAwait(false);
            var originalForms = await resolver.Forms(originalAuthor).ConfigureAwait(false);

            // WAWebProcessEncryptedMessageEditMsgs rejects an editor who is not the parent's author
            if (EditKinds.Contains(kind) && !IsSameUser(originalForms, addonForms))
                return Fail(MessageAddonFailureReason.SenderMismatch, kind, targetKey);

            var parent = await LookupParent(targetKey, deps, resolver).ConfigureAwait(false);
            if (parent == null) return Fail(MessageAddonFailureReason.ParentMissing, kind, targetKey);

            var secret = parent.MessageSecret;
            if (secret == null || secret.Length == 0) return Fail(MessageAddonFailureReason.SecretMissing, kind, targetKey);
            if (secret.Length != 32) return Fail(MessageAddonFailureReason.SecretBadLength, kind, targetKey);

            var candidates = BuildJidCandidates(originalForms, addonForms);
            CandidateDecryptResult decrypted;
            try
            {
                decrypted = MessageSecretCrypto.DecryptAddon(encPayload, encIv, secret, targetKey.Id, candidates, UseCase(kind));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fail(MessageAddonFailureReason.DecryptFailed, kind, targetKey, ex);
            }

            var used = candidates[decrypted.Index];
            Message.Types.PollVoteMessage? pollVote = null;
            Message.Types.ReactionMessage? reaction = null;
            Message.Types.EventResponseMessage? eventResponse = null;
            Message? message = null;
            try
            {
                switch (kind)
                {
                    case MessageAddonKind.PollVote: pollVote = Message.Types.PollVoteMessage.Parser.ParseFrom(decrypted.Plaintext); break;
                    case MessageAddonKind.EncReaction: reaction = Message.Types.ReactionMessage.Parser.ParseFrom(decrypted.Plaintext); break;
                    case MessageAddonKind.EventResponse: eventResponse = Message.Types.EventResponseMessage.Parser.ParseFrom(decrypted.Plaintext); break;
                    default: message = Message.Parser.ParseFrom(decrypted.Plaintext); break;
                }
            }
            catch (InvalidProtocolBufferException ex)
            {
                return Fail(MessageAddonFailureReason.DecodeFailed, kind, targetKey, ex);
            }

            var invalid = Validate(kind, pollVote, reaction, message, targetKey);
            if (invalid != null) return Fail(invalid.Value, kind, targetKey);

            if (kind == MessageAddonKind.MessageEdit && parent.TimestampS is > 0 && input.MessageTimestamp is > 0
                && input.MessageTimestamp.Value >= parent.TimestampS.Value + MessageEditWindowSeconds)
            {
                return Fail(MessageAddonFailureReason.OutsideEditWindow, kind, targetKey);
            }

            if (kind == MessageAddonKind.EncComment && message!.MessageContextInfo?.MessageSecret is not { IsEmpty: false })
            {
                // WAWebProcessCommentMsg: a comment without its own secret inherits the envelope's
                var outer = GetMessageSecret(input.Message);
                if (outer != null)
                {
                    message.MessageContextInfo ??= new MessageContextInfo();
                    message.MessageContextInfo.MessageSecret = ByteString.CopyFrom(outer);
                }
            }

            return new MessageAddonResult
            {
                Ok = true,
                Kind = kind,
                TargetKey = targetKey,
                PollVote = pollVote,
                Reaction = reaction,
                EventResponse = eventResponse,
                Message = message,
                UsedOriginal = used.OriginalSender,
                UsedAddon = used.AddonSender,
                Plaintext = decrypted.Plaintext
            };
        }

        private static MessageAddonFailureReason? Validate(MessageAddonKind kind, Message.Types.PollVoteMessage? pollVote, Message.Types.ReactionMessage? reaction, Message? message, MessageKey targetKey)
        {
            switch (kind)
            {
                case MessageAddonKind.PollVote:
                    return pollVote!.SelectedOptions.Any(hash => hash.Length != 32) ? MessageAddonFailureReason.InvalidPayload : null;
                case MessageAddonKind.EncReaction:
                    // WAWebReactionsEncryption rejects reactions without senderTimestampMs
                    return reaction!.HasSenderTimestampMs ? null : MessageAddonFailureReason.InvalidPayload;
                case MessageAddonKind.EventEdit:
                case MessageAddonKind.MessageEdit:
                case MessageAddonKind.PollEdit:
                    var editedId = message!.ProtocolMessage?.Key?.Id;
                    return !string.IsNullOrEmpty(editedId) && editedId != targetKey.Id ? MessageAddonFailureReason.InvalidPayload : null;
                default:
                    return null;
            }
        }

        private static async Task<MessageAddonResult> DecryptBotMessage(DecryptMessageAddonInput input, BotMessageInput bot, MessageAddonDeps deps)
        {
            const MessageAddonKind kind = MessageAddonKind.BotMessage;
            var key = input.Key;
            MessageSecretMessage envelope;
            try
            {
                envelope = MessageSecretMessage.Parser.ParseFrom(bot.Ciphertext);
            }
            catch (InvalidProtocolBufferException ex)
            {
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind, null, ex);
            }

            var chat = !string.IsNullOrEmpty(bot.TargetChatJid) ? bot.TargetChatJid : key.RemoteJid;
            var encIv = envelope.HasEncIv ? envelope.EncIv.ToByteArray() : null;
            var encPayload = envelope.HasEncPayload ? envelope.EncPayload.ToByteArray() : null;
            if (string.IsNullOrEmpty(bot.TargetId) || string.IsNullOrEmpty(chat) || encIv == null || encPayload == null || encIv.Length != 12 || encPayload.Length < 16)
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind);

            var resolver = new JidFormResolver(deps, [(deps.MeId, deps.MeLid)]);
            var targetSender = bot.TargetSenderJid;
            // WAWebBotMessageSecret: the target defaults to us; group targets carry the sender as participant
            var targetKey = new MessageKey
            {
                RemoteJid = JidNormalizedUser(chat),
                Id = bot.TargetId,
                FromMe = string.IsNullOrEmpty(targetSender) || resolver.IsMe(targetSender),
            };
            if (IsJidGroup(chat) && !string.IsNullOrEmpty(targetSender)) targetKey.Participant = JidNormalizedUser(targetSender);

            var parent = await LookupParent(targetKey, deps, resolver).ConfigureAwait(false);
            if (parent == null) return Fail(MessageAddonFailureReason.ParentMissing, kind, targetKey);

            var secret = parent.MessageSecret;
            if (secret == null || secret.Length == 0) return Fail(MessageAddonFailureReason.SecretMissing, kind, targetKey);
            if (secret.Length != 32) return Fail(MessageAddonFailureReason.SecretBadLength, kind, targetKey);

            // Without <meta target_sender_jid>, fbid (@bot) bots key on our LID and the rest on our PN
            // (WAWebBotMessageSecret, getMeLidUserOrThrow vs getMeUserOrThrow); try the other form second.
            var hasSender = !string.IsNullOrEmpty(targetSender);
            var senderForms = hasSender ? await resolver.Forms(targetSender!).ConfigureAwait(false) : resolver.Me();
            var preferLid = hasSender ? IsLidUser(ToPlainUserJid(targetSender)) : IsJidMetaAI(bot.Author);
            var ordered = preferLid ? new[] { senderForms.Lid, senderForms.Pn } : new[] { senderForms.Pn, senderForms.Lid };
            var targetSenders = (hasSender ? ordered.Append(senderForms.Stored) : ordered)
                .Where(jid => !string.IsNullOrEmpty(jid)).Select(jid => jid!).Distinct().ToList();

            var editFirst = !string.IsNullOrEmpty(bot.EditTargetId) && BotEditTypesTargetFirst.Contains(bot.EditType ?? "");
            var msgIds = (editFirst ? new[] { bot.EditTargetId, key.Id } : new[] { key.Id, bot.EditTargetId })
                .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToList();
            var botJid = JidNormalizedUser(bot.Author);
            if (targetSenders.Count == 0 || msgIds.Count == 0 || botJid.Length == 0)
                return Fail(MessageAddonFailureReason.InvalidEnvelope, kind, targetKey);

            var candidates = new List<BotMessageCandidate>();
            foreach (var sender in targetSenders)
                foreach (var msgId in msgIds)
                    candidates.Add(new BotMessageCandidate(msgId, sender, botJid));

            CandidateDecryptResult decrypted;
            try
            {
                decrypted = MessageSecretCrypto.DecryptBotMessage(encPayload, encIv, secret, candidates);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fail(MessageAddonFailureReason.DecryptFailed, kind, targetKey, ex);
            }

            Message message;
            try
            {
                // msmsg plaintext carries no PKCS7 padding (WAWebHandleMsgProcess)
                message = Message.Parser.ParseFrom(decrypted.Plaintext);
            }
            catch (InvalidProtocolBufferException ex)
            {
                return Fail(MessageAddonFailureReason.DecodeFailed, kind, targetKey, ex);
            }

            var used = candidates[decrypted.Index];
            return new MessageAddonResult
            {
                Ok = true,
                Kind = kind,
                Message = message,
                TargetKey = targetKey,
                UsedOriginal = used.TargetSender,
                UsedAddon = used.BotJid,
                Plaintext = decrypted.Plaintext
            };
        }
    }
}
