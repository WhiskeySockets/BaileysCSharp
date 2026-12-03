using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Messages
{

    public class MessageReceipt
    {
        public string MessageID { get; set; }
        public string RemoteJid { get; set; }
        public WebMessageInfo.Types.Status Status { get; set; }
        public long Time { get; set; }

        public override string ToString()
        {
            return $"[{DateTimeOffset.FromUnixTimeSeconds(Time).LocalDateTime:yyyy-MM-dd HH:mm}] -> {MessageID} status {Status} for {RemoteJid}";
        }
    }
}
