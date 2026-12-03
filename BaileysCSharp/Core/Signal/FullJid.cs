namespace BaileysCSharp.Core.Signal
{
    public class FullJid : JidWithDevice
    {
        public string Server { get; set; }
        public int? DomainType { get; set; }
    }
}
