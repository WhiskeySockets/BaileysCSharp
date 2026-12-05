using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events
{
    /// <summary>Non-generic part of an event descriptor (used as dictionary key and for logging).</summary>
    public abstract class BaileysEvent
    {
        internal BaileysEvent(string name, bool bufferable)
        {
            Name = name;
            Bufferable = bufferable;
        }

        /// <summary>Baileys wire name, for example <c>messages.upsert</c>.</summary>
        public string Name { get; }

        /// <summary>Member of Baileys' <c>BUFFERABLE_EVENT</c>: held while the emitter is buffering and consolidated on flush.</summary>
        internal bool Bufferable { get; }

        public override string ToString() => Name;
    }

    /// <summary>A typed event descriptor: the name is Baileys' event name, <typeparamref name="T"/> the payload type.</summary>
    public sealed class BaileysEvent<T> : BaileysEvent where T : class
    {
        internal BaileysEvent(string name, bool bufferable = false) : base(name, bufferable)
        {
        }
    }

    /// <summary>One descriptor per entry of Baileys' <c>BaileysEventMap</c> (plus the C# extensions at the end).</summary>
    public static class BaileysEvents
    {
        public static readonly BaileysEvent<ConnectionUpdate> ConnectionUpdate = new("connection.update");
        public static readonly BaileysEvent<CredsUpdate> CredsUpdate = new("creds.update");
        public static readonly BaileysEvent<MessageHistoryModel> MessagingHistorySet = new("messaging-history.set", true);
        public static readonly BaileysEvent<MessagingHistoryStatus> MessagingHistoryStatus = new("messaging-history.status");
        public static readonly BaileysEvent<IReadOnlyList<ChatModel>> ChatsUpsert = new("chats.upsert", true);
        /// <summary>Entries may be <see cref="ChatUpdate"/> (with a condition).</summary>
        public static readonly BaileysEvent<IReadOnlyList<ChatModel>> ChatsUpdate = new("chats.update", true);
        public static readonly BaileysEvent<IReadOnlyList<string>> ChatsDelete = new("chats.delete", true);
        public static readonly BaileysEvent<LidMapping> LidMappingUpdate = new("lid-mapping.update");
        public static readonly BaileysEvent<PresenceModel> PresenceUpdate = new("presence.update");
        public static readonly BaileysEvent<IReadOnlyList<ContactModel>> ContactsUpsert = new("contacts.upsert", true);
        public static readonly BaileysEvent<IReadOnlyList<ContactModel>> ContactsUpdate = new("contacts.update", true);
        public static readonly BaileysEvent<MessagesDelete> MessagesDelete = new("messages.delete", true);
        public static readonly BaileysEvent<IReadOnlyList<MessageUpdate>> MessagesUpdate = new("messages.update", true);
        public static readonly BaileysEvent<IReadOnlyList<MessageMediaUpdate>> MessagesMediaUpdate = new("messages.media-update");
        /// <summary>Payload is the existing <see cref="MessageEventModel"/> (Type Append or Notify).</summary>
        public static readonly BaileysEvent<MessageEventModel> MessagesUpsert = new("messages.upsert", true);
        public static readonly BaileysEvent<IReadOnlyList<MessageReactionModel>> MessagesReaction = new("messages.reaction", true);
        public static readonly BaileysEvent<IReadOnlyList<MessageReceiptUpdate>> MessageReceiptUpdate = new("message-receipt.update", true);
        public static readonly BaileysEvent<IReadOnlyList<GroupMetadataModel>> GroupsUpsert = new("groups.upsert");
        public static readonly BaileysEvent<IReadOnlyList<GroupMetadataModel>> GroupsUpdate = new("groups.update", true);
        public static readonly BaileysEvent<GroupParticipantUpdateModel> GroupParticipantsUpdate = new("group-participants.update");
        public static readonly BaileysEvent<GroupJoinRequest> GroupJoinRequest = new("group.join-request");
        public static readonly BaileysEvent<GroupMemberTagUpdate> GroupMemberTagUpdate = new("group.member-tag.update");
        public static readonly BaileysEvent<BlocklistSet> BlocklistSet = new("blocklist.set");
        public static readonly BaileysEvent<BlocklistUpdate> BlocklistUpdate = new("blocklist.update");
        public static readonly BaileysEvent<IReadOnlyList<WaCallEvent>> Call = new("call");
        public static readonly BaileysEvent<LabelEdit> LabelsEdit = new("labels.edit");
        public static readonly BaileysEvent<LabelAssociationUpdate> LabelsAssociation = new("labels.association");
        public static readonly BaileysEvent<NewsletterReaction> NewsletterReaction = new("newsletter.reaction");
        public static readonly BaileysEvent<NewsletterView> NewsletterView = new("newsletter.view");
        public static readonly BaileysEvent<NewsletterParticipantsUpdate> NewsletterParticipantsUpdate = new("newsletter-participants.update");
        public static readonly BaileysEvent<NewsletterSettingsUpdate> NewsletterSettingsUpdate = new("newsletter-settings.update");
        public static readonly BaileysEvent<MessageCappingUpdate> MessageCappingUpdate = new("message-capping.update");
        public static readonly BaileysEvent<ChatLock> ChatsLock = new("chats.lock");
        public static readonly BaileysEvent<SettingsUpdate> SettingsUpdate = new("settings.update");

        // C# extensions (not part of Baileys' event map)
        public static readonly BaileysEvent<SyncState> SyncProgress = new("sync.progress");
        public static readonly BaileysEvent<IReadOnlyList<NewsletterMetaData>> NewsletterMetadataUpsert = new("newsletter-metadata.upsert");
        public static readonly BaileysEvent<IReadOnlyList<NewsletterMetaData>> NewsletterMetadataUpdate = new("newsletter-metadata.update");
        public static readonly BaileysEvent<IReadOnlyList<NewsletterMetaData>> NewsletterMetadataDelete = new("newsletter-metadata.delete");
    }

    // ---- payloads --------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Partial connection state (Baileys <c>Partial&lt;ConnectionState&gt;</c>): only the members that were set are meaningful.
    /// <see cref="Qr"/> distinguishes "not set" from "set to null" (clearing the QR) through <see cref="HasQr"/>.
    /// </summary>
    public sealed class ConnectionUpdate
    {
        private string? qr;

        public WAConnectionState? Connection { get; set; }
        public LastDisconnect? LastDisconnect { get; set; }
        public bool? IsNewLogin { get; set; }
        public bool? ReceivedPendingNotifications { get; set; }
        public bool? IsOnline { get; set; }
        /// <summary>Baileys <c>reachoutTimeLock</c>: the account's restriction state.</summary>
        public ReachoutTimelockState? ReachoutTimeLock { get; set; }

        public bool HasQr { get; private set; }

        /// <summary>The QR payload; assigning null explicitly clears a previously emitted QR (<see cref="HasQr"/> is then true).</summary>
        public string? Qr
        {
            get => qr;
            set
            {
                qr = value;
                HasQr = true;
            }
        }

        /// <summary>Applies the members that are set onto <paramref name="state"/> (Baileys apps do <c>Object.assign(state, update)</c>).</summary>
        public void ApplyTo(ConnectionState state)
        {
            if (Connection.HasValue) state.Connection = Connection.Value;
            if (HasQr) state.QR = qr;
            if (IsNewLogin.HasValue) state.IsNewLogin = IsNewLogin;
            if (IsOnline.HasValue) state.IsOnline = IsOnline;
            if (ReceivedPendingNotifications.HasValue) state.ReceivedPendingNotifications = ReceivedPendingNotifications.Value;
            if (LastDisconnect != null) state.LastDisconnect = LastDisconnect;
            if (ReachoutTimeLock != null) state.ReachoutTimeLock = ReachoutTimeLock;
        }
    }

    /// <summary>Credentials changed. The creds object is mutated in place by the producers (as before), this carries the merged result.</summary>
    public sealed class CredsUpdate
    {
        public CredsUpdate(Auth.AuthenticationCreds creds)
        {
            Creds = creds;
        }

        public Auth.AuthenticationCreds Creds { get; }
    }

    public enum MessagingHistoryStatusKind
    {
        Complete,
        Paused,
    }

    public sealed record MessagingHistoryStatus(HistorySync.Types.HistorySyncType SyncType, MessagingHistoryStatusKind Status, bool Explicit);

    public sealed record LidMapping(string Pn, string Lid);

    /// <summary>A chat update that is only applied once <see cref="Conditional"/> evaluates to true (Baileys <c>ChatUpdate.conditional</c>).</summary>
    public class ChatUpdate : ChatModel
    {
        /// <summary>true: apply now; false: drop; null: not decidable yet, keep it across flushes. Runs under the emitter's internal lock: it must be quick and must not call the emitter.</summary>
        public Func<IBufferedEventView, bool?>? Conditional { get; set; }
    }

    /// <summary>Read-only view of the buffered events for <see cref="ChatUpdate.Conditional"/>.</summary>
    public interface IBufferedEventView
    {
        bool HasMessageUpsert(MessageKey key);
        bool HasHistoryMessage(MessageKey key);
        bool HasChatUpsert(string chatId);
        bool HasHistoryChat(string chatId);
        bool HasHistorySet { get; }
    }

    /// <summary><c>messages.delete</c>: either specific keys or every message of a chat.</summary>
    public abstract record MessagesDelete
    {
        private protected MessagesDelete() { }
    }

    public sealed record MessagesDeleteKeys(IReadOnlyList<MessageKey> Keys) : MessagesDelete;

    public sealed record MessagesDeleteAll(string Jid) : MessagesDelete;

    public sealed record MessageMediaUpdate(MessageKey Key, byte[]? Ciphertext, byte[]? Iv, Exception? Error);

    /// <summary>
    /// <c>message-receipt.update</c> item. <see cref="Status"/> is a C# extension carrying the status of receipts that come from the legacy
    /// <see cref="MessageReceipt"/> shape.
    /// </summary>
    public sealed class MessageReceiptUpdate
    {
        public MessageReceiptUpdate(MessageKey key, UserReceipt receipt)
        {
            Key = key;
            Receipt = receipt;
        }

        public MessageKey Key { get; }
        public UserReceipt Receipt { get; }
        public WebMessageInfo.Types.Status? Status { get; set; }
    }

    public sealed record GroupJoinRequest(string Id, string Author, string? AuthorPn, string? AuthorUsername, string Participant, string? ParticipantPn, string Action, string Method);

    public sealed record GroupMemberTagUpdate(string GroupId, string Participant, string? ParticipantAlt, string Label, long? MessageTimestamp);

    public sealed record BlocklistSet(IReadOnlyList<string> Blocklist);

    public sealed record BlocklistUpdate(IReadOnlyList<string> Blocklist, string Type);

    /// <summary>Baileys <c>WACallUpdateType</c> values.</summary>
    public static class WaCallStatus
    {
        public const string Offer = "offer";
        public const string Ringing = "ringing";
        public const string PreAccept = "preaccept";
        public const string Transport = "transport";
        public const string RelayLatency = "relaylatency";
        public const string Timeout = "timeout";
        public const string Reject = "reject";
        public const string Accept = "accept";
        public const string Terminate = "terminate";
    }

    /// <summary>Baileys <c>WACallEvent</c> (Types/Call.ts), the items of the <c>call</c> event. <see cref="Status"/> is one of <see cref="WaCallStatus"/>.</summary>
    public sealed record WaCallEvent
    {
        public string ChatId { get; set; } = "";
        public string From { get; set; } = "";
        public string? CallerPn { get; set; }
        public bool? IsGroup { get; set; }
        public string? GroupJid { get; set; }
        public string Id { get; set; } = "";
        public DateTime Date { get; set; }
        public bool? IsVideo { get; set; }
        public string Status { get; set; } = WaCallStatus.Ringing;
        public bool Offline { get; set; }
        public double? LatencyMs { get; set; }
    }

    /// <summary>Baileys <c>Label</c> (<c>labels.edit</c>); <see cref="PredefinedId"/> is the stringified predefined label id when set.</summary>
    public sealed record LabelEdit(string Id, string Name, int Color, bool Deleted, string? PredefinedId = null);

    /// <summary>Baileys <c>LabelAssociation</c>: <see cref="Type"/> is a <see cref="Types.Chats.LabelAssociationType"/>; <see cref="MessageId"/> is only set for message associations.</summary>
    public sealed record LabelAssociation(string Type, string ChatId, string LabelId, string? MessageId);

    /// <summary><c>labels.association</c>: <see cref="Type"/> is <c>add</c> or <c>remove</c>.</summary>
    public sealed record LabelAssociationUpdate(LabelAssociation Association, string Type);

    public sealed record NewsletterReaction(string Id, string ServerId, string? Code, int? Count, bool? Removed);

    public sealed record NewsletterView(string Id, string ServerId, int Count);

    public sealed record NewsletterParticipantsUpdate(string Id, string Author, string User, string NewRole, string Action);

    public sealed record NewsletterSettingsUpdate(string Id, object? Update);

    /// <summary><c>message-capping.update</c>: the payload is Baileys' <c>NewChatMessageCapInfo</c>.</summary>
    public sealed record MessageCappingUpdate(NewChatMessageCapInfo Info);

    public sealed record ChatLock(string Id, bool Locked);

    /// <summary><c>settings.update</c>: <see cref="Setting"/> is Baileys' discriminator (<c>unarchiveChats</c>, <c>locale</c>, ...), <see cref="Value"/> its value.</summary>
    public sealed record SettingsUpdate(string Setting, object? Value);
}
