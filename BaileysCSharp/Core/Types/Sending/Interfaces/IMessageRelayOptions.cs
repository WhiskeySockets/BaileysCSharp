using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    /// <summary>Baileys <c>newsletterMutation</c>.</summary>
    public enum NewsletterMutation
    {
        None,
        /// <summary><c>edit="3"</c></summary>
        Edit,
        /// <summary><c>edit="8"</c>, no payload</summary>
        Revoke,
    }

    public interface IMessageRelayOptions : IMinimalRelayOptions
    {
        public MessageParticipant Participant { get; set; }
        public Dictionary<string, string> AdditionalAttributes { get; set; }
        public bool? UseUserDevicesCache { get; set; }

        /// <summary>Extra nodes appended to the stanza content (Baileys <c>additionalNodes</c>).</summary>
        public List<BinaryNode>? AdditionalNodes { get; set; }

        public List<string>? StatusJidList { get; set; }

        /// <summary>Baileys <c>newsletterSubscriberOnly</c>: marks a channel post <c>is_wamo_sub</c>.</summary>
        public bool NewsletterSubscriberOnly { get; set; }

        /// <summary>Baileys <c>newsletterMutation</c>: the relay is a channel edit or delete of the post <c>MessageID</c>.</summary>
        public NewsletterMutation NewsletterMutation { get; set; }

        /// <summary>Baileys <c>newsletterMessage</c>: the message that gets the <c>server_id</c> (and SERVER_ACK status) of the ack.</summary>
        public Proto.WebMessageInfo? NewsletterMessage { get; set; }

        /// <summary>Wait for the server ack of a channel post too (an edit or delete always waits).</summary>
        public bool AwaitServerAck { get; set; }

        /// <summary>Baileys <c>groupStatus</c>: marks the stanza as a group status (<c>&lt;meta is_group_status="true"/&gt;</c>); the jid must be a group. A retry resend of a group status carries the flag too.</summary>
        public bool GroupStatus { get; set; }

        /// <summary>
        /// Baileys <c>groupDirectReceivers</c>: send to these group members (and my other devices) with pairwise sessions only, as WA Web does for
        /// history bundles (WAWebSendGroupDirectJob, FanoutType.GROUP_DIRECT). The jid must be a group.
        /// </summary>
        public List<string>? GroupDirectReceivers { get; set; }
    }
}
