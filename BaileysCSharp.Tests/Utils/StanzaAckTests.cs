using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Baileys buildAckStanza rules (Utils/stanza-ack.ts) and the NACK/server error code tables.</summary>
    public class StanzaAckTests
    {
        private const string Me = "111:2@s.whatsapp.net";

        private static BinaryNode Node(string tag, params (string key, string value)[] attrs)
        {
            var node = new BinaryNode(tag);
            foreach (var (key, value) in attrs) node.attrs[key] = value;
            return node;
        }

        [Test]
        public void BasicAck_HasIdToAndClass()
        {
            var ack = StanzaAck.Build(Node("receipt", ("id", "A1"), ("from", "123@s.whatsapp.net")));

            Assert.That(ack.tag, Is.EqualTo("ack"));
            Assert.That(ack.attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["id"] = "A1", ["to"] = "123@s.whatsapp.net", ["class"] = "receipt",
            }));
        }

        [Test]
        public void MessageAck_AlwaysCarriesFromMe_EvenWithoutUnavailableChild()
        {
            var ack = StanzaAck.Build(Node("message", ("id", "A1"), ("from", "123@s.whatsapp.net")), null, Me);
            Assert.That(ack.attrs["from"], Is.EqualTo(Me));
        }

        [Test]
        public void NonMessageAck_NeverCarriesFrom()
        {
            foreach (var tag in new[] { "receipt", "notification", "call" })
            {
                var ack = StanzaAck.Build(Node(tag, ("id", "A1"), ("from", "123@s.whatsapp.net")), null, Me);
                Assert.That(ack.attrs.ContainsKey("from"), Is.False, tag);
            }
        }

        [Test]
        public void MessageAck_WithoutMeId_HasNoFrom()
        {
            var ack = StanzaAck.Build(Node("message", ("id", "A1"), ("from", "123@s.whatsapp.net")));
            Assert.That(ack.attrs.ContainsKey("from"), Is.False);
        }

        [Test]
        public void Type_IsCopiedWheneverPresent_ForEveryTag()
        {
            foreach (var tag in new[] { "message", "receipt", "notification" })
            {
                var ack = StanzaAck.Build(Node(tag, ("id", "A1"), ("from", "1@s.whatsapp.net"), ("type", "text")), null, Me);
                Assert.That(ack.attrs["type"], Is.EqualTo("text"), tag);
            }

            Assert.That(StanzaAck.Build(Node("message", ("id", "A1"), ("from", "1@s.whatsapp.net")), null, Me).attrs.ContainsKey("type"), Is.False);
        }

        [Test]
        public void ParticipantAndRecipient_AreCopied()
        {
            var ack = StanzaAck.Build(Node("message", ("id", "A1"), ("from", "g@g.us"), ("participant", "5@s.whatsapp.net"), ("recipient", "6@s.whatsapp.net")), null, Me);
            Assert.That(ack.attrs["participant"], Is.EqualTo("5@s.whatsapp.net"));
            Assert.That(ack.attrs["recipient"], Is.EqualTo("6@s.whatsapp.net"));
            Assert.That(ack.attrs["to"], Is.EqualTo("g@g.us"));
        }

        [Test]
        public void ErrorCode_BecomesNackWithErrorAttribute()
        {
            var nack = StanzaAck.Build(Node("message", ("id", "A1"), ("from", "1@s.whatsapp.net")), NackReasons.UnhandledError, Me);
            Assert.That(nack.attrs["error"], Is.EqualTo("500"));
        }

        [Test]
        public void ErrorCode_NullOrZero_AddsNoErrorAttribute()
        {
            var node = Node("message", ("id", "A1"), ("from", "1@s.whatsapp.net"));
            Assert.That(StanzaAck.Build(node, null, Me).attrs.ContainsKey("error"), Is.False);
            Assert.That(StanzaAck.Build(node, 0, Me).attrs.ContainsKey("error"), Is.False);
        }

        [Test]
        public void NackReasonsAndServerCodes_MatchBaileys()
        {
            Assert.That(NackReasons.SenderReachoutTimelocked, Is.EqualTo(463));
            Assert.That(NackReasons.ParsingError, Is.EqualTo(487));
            Assert.That(NackReasons.UnrecognizedStanza, Is.EqualTo(488));
            Assert.That(NackReasons.UnrecognizedStanzaClass, Is.EqualTo(489));
            Assert.That(NackReasons.UnrecognizedStanzaType, Is.EqualTo(490));
            Assert.That(NackReasons.InvalidProtobuf, Is.EqualTo(491));
            Assert.That(NackReasons.InvalidHostedCompanionStanza, Is.EqualTo(493));
            Assert.That(NackReasons.MissingMessageSecret, Is.EqualTo(495));
            Assert.That(NackReasons.SignalErrorOldCounter, Is.EqualTo(496));
            Assert.That(NackReasons.MessageDeletedOnPeer, Is.EqualTo(499));
            Assert.That(NackReasons.UnhandledError, Is.EqualTo(500));
            Assert.That(NackReasons.UnsupportedAdminRevoke, Is.EqualTo(550));
            Assert.That(NackReasons.UnsupportedLIDGroup, Is.EqualTo(551));
            Assert.That(NackReasons.DBOperationFailed, Is.EqualTo(552));
            Assert.That(ServerErrorCodes.MessageAccountRestriction, Is.EqualTo("463"));
            Assert.That(ServerErrorCodes.SmaxInvalid, Is.EqualTo("479"));
        }
    }
}
