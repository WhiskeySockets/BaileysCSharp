using BaileysCSharp.Core.Events;

namespace BaileysCSharp.Core.Exceptions
{
    public class BoomData
    {
        public BoomData(DisconnectReason statusCode)
        {
            StatusCode = (int)statusCode;
        }
        public BoomData(int statusCode)
        {
            StatusCode = statusCode;
        }
        public BoomData(Dictionary<string, string> data)
        {
            Data = data;
        }
        public BoomData(int statusCode, Dictionary<string, string> data)
        {
            StatusCode = statusCode;
            Data = data;
        }

        public int StatusCode { get; set; }
        public Dictionary<string, string> Data { get; set; }

        /// <summary>Baileys <c>data</c> when it is not a string map (for example the first GraphQL error of a MEX query, or the response node).</summary>
        public object? Payload { get; set; }
    }

    [Serializable]
    public class Boom : Exception
    {
        public Boom() { }
        public Boom(string message, DisconnectReason reason) : base(message)
        {
            Reason = reason;
        }
        public Boom(string message, BoomData data) : base(message)
        {
            Data = data;
        }
        public Boom(string message) : base(message)
        {
            Reason = DisconnectReason.None;
        }

        public DisconnectReason Reason { get; }

        /// <summary>Baileys <c>data.isMissingKey</c>: an app-state sync key is missing (the collection is "blocked" until the key arrives).</summary>
        public bool IsMissingKey { get; init; }
        public BoomData Data { get; }
    }

}
