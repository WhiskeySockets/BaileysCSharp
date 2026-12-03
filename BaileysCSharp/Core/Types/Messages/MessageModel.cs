using Google.Protobuf;
using LiteDB;
using Proto;
using BaileysCSharp.Core.Store;

namespace BaileysCSharp.Core.Types.Messages
{

    public class MessageModel : IMayHaveID
    {
        [BsonId]
        public string ID { get; set; }

        public string MessageType { get; set; }
        public string RemoteJid { get; set; }
        public bool FromMe { get; internal set; }

        //THIS IS A VERY BAD APPROACH, TEMPORARY ONLY, I WAS LAZY
        public byte[] Message { get; set; }

        public DateTime MessageDate { get; set; }

        public MessageModel()
        {
        }

        public MessageModel(WebMessageInfo info)
        {
            ID = info.Key.Id;
            MessageType = info.MessageStubType.ToString();
            RemoteJid = info.Key.RemoteJid;
            FromMe = info.Key.FromMe;
           
            try
            {
                var protocolMsg = info.Message?.ProtocolMessage ?? null;
                var messageTimestamp = protocolMsg != null && protocolMsg.TimestampMs != 0
                                  ? Math.Floor((protocolMsg.TimestampMs / 1000M))
                                  : info.MessageTimestamp;
                MessageDate = DateTimeOffset.FromUnixTimeSeconds((long)info.MessageTimestamp).LocalDateTime;
            }
            catch (Exception e)
            {
                if (info.MessageTimestamp > 253402300799)
                {
                    MessageDate = DateTimeOffset.FromUnixTimeMilliseconds((long)info.MessageTimestamp).LocalDateTime;
                }
                else
                {
                    MessageDate = DateTimeOffset.FromUnixTimeSeconds((long)info.MessageTimestamp).LocalDateTime;
                }
            }


            //THIS IS A VERY BAD APPROACH, TEMPORARY ONLY, I WAS LAZY
            Message = info.ToByteArray();
        }

        public string GetID()
        {
            return ID;
        }

        //THIS IS A VERY BAD APPROACH, TEMPORARY ONLY, I WAS LAZY
        public WebMessageInfo ToMessageInfo()
        {
            return WebMessageInfo.Parser.ParseFrom(Message);
        }


        public List<MessageReceipt> Receipts { get; set; }

    }
}
