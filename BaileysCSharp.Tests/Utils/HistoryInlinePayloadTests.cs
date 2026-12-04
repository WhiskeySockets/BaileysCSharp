using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;
using System.IO.Compression;

namespace BaileysCSharp.Tests.Utils
{
    public class HistoryInlinePayloadTests
    {
        private static HistorySync Sample(HistorySync.Types.HistorySyncType type = HistorySync.Types.HistorySyncType.InitialBootstrap)
        {
            var sync = new HistorySync { SyncType = type, Progress = 42, ChunkOrder = 3 };
            var conv = new Conversation { Id = "1234@s.whatsapp.net", Name = "Alice" };
            conv.Messages.Add(new HistorySyncMsg
            {
                Message = new WebMessageInfo { Key = new MessageKey { RemoteJid = "1234@s.whatsapp.net", FromMe = false, Id = "A1" }, MessageTimestamp = 10 }
            });
            sync.Conversations.Add(conv);
            sync.PhoneNumberToLidMappings.Add(new PhoneNumberToLIDMapping { PnJid = "1234@s.whatsapp.net", LidJid = "99@lid" });
            sync.PhoneNumberToLidMappings.Add(new PhoneNumberToLIDMapping { PnJid = "5@s.whatsapp.net" }); // incomplete: ignored
            return sync;
        }

        private static byte[] ZLib(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(data);
            return ms.ToArray();
        }

        [Test]
        public async Task InlinePayload_IsInflatedWithoutDownloading()
        {
            // no DirectPath / MediaKey: a download attempt would fail, so success proves the inline path is used
            var notification = new Message.Types.HistorySyncNotification
            {
                InitialHistBootstrapInlinePayload = ByteString.CopyFrom(ZLib(Sample().ToByteArray())),
                ChunkOrder = 3,
            };

            var result = await HistoryUtil.DownloadAndProcessHistorySyncNotification(notification);

            Assert.That(result.Chats.Select(c => c.ID), Is.EqualTo(new[] { "1234@s.whatsapp.net" }));
            Assert.That(result.Messages, Has.Count.EqualTo(1));
            Assert.That(result.SyncType, Is.EqualTo(HistorySync.Types.HistorySyncType.InitialBootstrap));
            Assert.That(result.Progress, Is.EqualTo(42u));
        }

        [Test]
        public void ProcessHistory_CarriesLidPnMappings_AndSkipsIncompleteOnes()
        {
            var result = HistoryUtil.ProcessHistoryMessage(Sample());

            Assert.That(result.LidPnMappings, Has.Count.EqualTo(1));
            Assert.That(result.LidPnMappings![0].Pn, Is.EqualTo("1234@s.whatsapp.net"));
            Assert.That(result.LidPnMappings[0].Lid, Is.EqualTo("99@lid"));
        }

        [Test]
        public void ProcessHistory_OnDemand_ProcessesConversations()
        {
            var result = HistoryUtil.ProcessHistoryMessage(Sample(HistorySync.Types.HistorySyncType.OnDemand));

            Assert.That(result.Chats, Has.Count.EqualTo(1));
            Assert.That(result.Messages, Has.Count.EqualTo(1));
        }
    }
}
