namespace BaileysCSharp.Core.Exceptions
{
    [Serializable]
    public class GroupCipherException : Exception
    {
        public GroupCipherException() { }
        public GroupCipherException(string message) : base(message) { }
    }

}
