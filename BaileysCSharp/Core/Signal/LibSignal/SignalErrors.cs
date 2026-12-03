using Google.Protobuf;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    // Mirrors libsignal-node errors.js.

    public class SignalError : Exception
    {
        public SignalError() { }
        public SignalError(string message) : base(message) { }
        public SignalError(string message, Exception inner) : base(message, inner) { }
    }

    public class UntrustedIdentityKeyError : SignalError
    {
        public UntrustedIdentityKeyError(string address, ByteString? identityKey = null) : base($"{address} is not trusted")
        {
            Address = address;
            IdentityKey = identityKey;
        }

        public string Address { get; }
        public ByteString? IdentityKey { get; }
    }

    public class SessionError : SignalError
    {
        public SessionError() { }
        public SessionError(string message) : base(message) { }
        public SessionError(string message, Exception inner) : base(message, inner) { }
    }

    public class MessageCounterError : SessionError
    {
        public MessageCounterError(string message) : base(message) { }
    }

    public class PreKeyError : SessionError
    {
        public PreKeyError(string message) : base(message) { }
    }
}
