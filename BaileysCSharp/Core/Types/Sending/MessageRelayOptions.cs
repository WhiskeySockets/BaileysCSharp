using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Types.Sending
{
    public class MessageRelayOptions : IMessageRelayOptions
    {
        public MessageRelayOptions()
        {
            AdditionalAttributes = new Dictionary<string, string>();
        }
        public MessageParticipant Participant { get; set; }
        public Dictionary<string, string> AdditionalAttributes { get; set; }
        public bool? UseUserDevicesCache { get; set; }
        public List<BinaryNode>? AdditionalNodes { get; set; }
        public List<string>? StatusJidList { get; set; }
        public string MessageID { get; set; }
    }
}
