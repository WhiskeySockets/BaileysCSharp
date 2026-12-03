namespace BaileysCSharp.Core.Exceptions
{


    [Serializable]
    public class MessageCounterError : Exception
    {
        public MessageCounterError() { }
        public MessageCounterError(string message) : base(message) { }
    }
}
