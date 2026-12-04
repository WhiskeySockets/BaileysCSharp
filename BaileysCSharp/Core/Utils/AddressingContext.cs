using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys <c>extractAddressingContext</c> result.</summary>
    /// <param name="AddressingMode"><c>lid</c> or <c>pn</c>.</param>
    /// <param name="SenderAlt">The sender's address in the other namespace (the PN when the sender is a LID and vice versa), without device.</param>
    /// <param name="RecipientAlt">Same for the recipient.</param>
    public sealed record AddressingContext(string AddressingMode, string? SenderAlt, string? RecipientAlt)
    {
        /// <summary>
        /// Baileys <c>extractAddressingContext</c>: the sender is <c>participant</c> or else <c>from</c>; the mode is the
        /// <c>addressing_mode</c> attribute or, when absent, derived from the sender server. For <c>lid</c> mode the alternates are the
        /// <c>participant_pn</c>/<c>sender_pn</c>/<c>peer_recipient_pn</c> and <c>recipient_pn</c> attributes, for <c>pn</c> mode the
        /// <c>*_lid</c> ones.
        /// </summary>
        public static AddressingContext Extract(BinaryNode stanza)
        {
            static string? NonEmpty(string? v) => string.IsNullOrEmpty(v) ? null : v;

            var sender = NonEmpty(stanza.getattr("participant")) ?? stanza.getattr("from");
            var addressingMode = NonEmpty(stanza.getattr("addressing_mode")) ?? (sender != null && sender.EndsWith("lid") ? "lid" : "pn");

            string? senderAlt;
            string? recipientAlt;
            if (addressingMode == "lid")
            {
                // LID-addressed: sender is a LID, the alternate is the PN
                senderAlt = NonEmpty(stanza.getattr("participant_pn")) ?? NonEmpty(stanza.getattr("sender_pn")) ?? NonEmpty(stanza.getattr("peer_recipient_pn"));
                recipientAlt = NonEmpty(stanza.getattr("recipient_pn"));
            }
            else
            {
                // PN-addressed: sender is a PN, the alternate is the LID
                senderAlt = NonEmpty(stanza.getattr("participant_lid")) ?? NonEmpty(stanza.getattr("sender_lid")) ?? NonEmpty(stanza.getattr("peer_recipient_lid"));
                recipientAlt = NonEmpty(stanza.getattr("recipient_lid"));
            }

            return new AddressingContext(addressingMode, senderAlt, recipientAlt);
        }
    }
}
