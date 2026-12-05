namespace BaileysCSharp.Core.WAM
{
    /// <summary>Ordered name/value pairs (upstream uses a JS object, whose entry order is the encoding order).</summary>
    public class WamFields : List<KeyValuePair<string, object?>>
    {
        public void Add(string name, object? value) => Add(new KeyValuePair<string, object?>(name, value));
    }

    /// <summary>One analytics event: <c>{ [name]: { props, globals } }</c> upstream.</summary>
    public class WamEvent
    {
        public WamEvent(string name) { Name = name; }

        public string Name { get; }

        /// <summary>Event properties by upstream name. Enum-typed props accept the enum name (string) or its number.</summary>
        public WamFields Props { get; } = new();

        /// <summary>Global attributes emitted before the event.</summary>
        public WamFields Globals { get; } = new();
    }

    /// <summary>Baileys <c>BinaryInfo</c> (WAM/BinaryInfo.ts).</summary>
    public class BinaryInfo
    {
        public int ProtocolVersion { get; set; } = 5;
        public int Sequence { get; set; } = 0;
        public List<WamEvent> Events { get; set; } = new();

        /// <summary>Chunks written by the last <see cref="WamEncoder.EncodeWAM"/>.</summary>
        public List<byte[]> Buffer { get; set; } = new();
    }
}
