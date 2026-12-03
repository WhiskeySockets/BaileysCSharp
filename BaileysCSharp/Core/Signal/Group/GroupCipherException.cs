using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Signal.Group
{
    public class GroupCipherException : SignalError
    {
        public GroupCipherException() { }
        public GroupCipherException(string message) : base(message) { }
    }
}
