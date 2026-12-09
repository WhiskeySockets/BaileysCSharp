using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>The proto is the upstream WAProto.proto converted to proto2 + <c>optional</c> on bare scalars: new messages exist, presence (Has*) works, old wire bytes still parse.</summary>
    public class ProtoSmokeTests
    {
        [Test]
        public void GroupHistoryToggleAction_ExistsAndRoundTripsInsideSyncActionValue()
        {
            var value = new SyncActionValue
            {
                GroupHistoryToggleAction = new SyncActionValue.Types.GroupHistoryToggleAction
                {
                    GroupHistoryToggleMode = SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On,
                },
            };

            var parsed = SyncActionValue.Parser.ParseFrom(value.ToByteArray());

            Assert.That(parsed.GroupHistoryToggleAction, Is.Not.Null);
            Assert.That(parsed.GroupHistoryToggleAction.GroupHistoryToggleMode,
                Is.EqualTo(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On));
            Assert.That(parsed.MuteAction, Is.Null);
        }

        [Test]
        public void ConvertedBareScalars_KeepPresence()
        {
            // "string id = 1" is bare in the upstream file; the conversion makes it optional so Has* exists and an explicit empty value survives
            var unset = new Conversation();
            Assert.That(unset.HasId, Is.False);

            var empty = Conversation.Parser.ParseFrom(new Conversation { Id = "" }.ToByteArray());
            Assert.That(empty.HasId, Is.True);

            var sync = new HistorySync();
            Assert.That(sync.HasSyncType, Is.False);
            Assert.That(HistorySync.Parser.ParseFrom(new HistorySync { SyncType = HistorySync.Types.HistorySyncType.InitialBootstrap }.ToByteArray()).HasSyncType, Is.True);
        }

        [Test]
        public void SiblingEnumValueClash_WasRenamedWithoutChangingTheWireValue()
        {
            // upstream has OpeningEncryptionNoticeOrigin.UNKNOWN and PollContentType.UNKNOWN as siblings, which protoc rejects; the former is prefixed
            var origin = MsgOpaqueData.Types.OpeningEncryptionNoticeOrigin.Unknown;
            Assert.That((int)origin, Is.EqualTo(0));
            Assert.That((int)MsgOpaqueData.Types.PollContentType.Unknown, Is.EqualTo(0));
        }

        [Test]
        public void ProtocolMessage_StillCarriesTheOldFieldsWeUse()
        {
            var message = new Message
            {
                ProtocolMessage = new Message.Types.ProtocolMessage
                {
                    Type = Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification,
                    HistorySyncNotification = new Message.Types.HistorySyncNotification { DirectPath = "/x", SyncType = Message.Types.HistorySyncType.Recent },
                },
            };

            var parsed = Message.Parser.ParseFrom(message.ToByteArray());

            Assert.That(parsed.ProtocolMessage.HistorySyncNotification.DirectPath, Is.EqualTo("/x"));
            Assert.That(parsed.ProtocolMessage.HasType, Is.True);
        }
    }
}
