using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Types.Groups
{
    /// <summary>One affected participant of <c>groupParticipantsUpdate</c>.</summary>
    public class GroupParticipantResult
    {
        /// <summary>The <c>error</c> attribute or <c>200</c>.</summary>
        public string Status { get; set; } = "200";

        /// <summary>The participant's jid; the LID in a LID-addressed group.</summary>
        public string? Jid { get; set; }

        /// <summary>The participant's phone number jid from <c>phone_number</c> (WASmaxInGroupsPhoneNumberMixin, #3092), when the server sends it.</summary>
        public string? PhoneNumber { get; set; }

        public BinaryNode? Content { get; set; }
    }
}
