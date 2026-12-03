using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    public class SessionDecryptResult
    {
        public Session Session { get; set; }
        public byte[] PlainText { get; set; }
    }

}