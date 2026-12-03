namespace BaileysCSharp.Core.Signal.Group
{
    /// <summary>Which group participants already received our sender key (Baileys <c>sender-key-memory</c>: <c>{ jid: bool }</c>).</summary>
    public class SenderKeyMemory : Dictionary<string, bool>
    {
        public SenderKeyMemory()
        {

        }
    }
}
