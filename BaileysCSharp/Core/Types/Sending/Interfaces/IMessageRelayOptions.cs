using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IMessageRelayOptions : IMinimalRelayOptions
    {
        public MessageParticipant Participant { get; set; }
        public Dictionary<string, string> AdditionalAttributes { get; set; }
        public bool? UseUserDevicesCache { get; set; }

        /// <summary>Extra nodes appended to the stanza content (Baileys <c>additionalNodes</c>).</summary>
        public List<BinaryNode>? AdditionalNodes { get; set; }

        public List<string>? StatusJidList { get; set; }
    }
}
