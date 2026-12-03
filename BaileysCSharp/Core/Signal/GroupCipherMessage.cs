namespace BaileysCSharp.Core.Signal
{
    public class GroupCipherMessage
    {
        public byte[] CipherText { get; set; }
        public byte[] SenderKeyDistributionMessage { get; set; }
    }
}
