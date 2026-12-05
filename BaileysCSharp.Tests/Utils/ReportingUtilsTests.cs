using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using static Proto.Message.Types;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>
    /// Reporting token. The vector was produced by running the algorithm of Baileys' reporting-utils.ts (field table, filtered re-encoding,
    /// HKDF-SHA256 with the "Report Token" info, HMAC-SHA256 truncated to 16 bytes) on this message: conversation, an extendedTextMessage
    /// with a dropped matchedText and contextInfo sub fields, and a messageContextInfo carrying the secret 01..20.
    /// </summary>
    public class ReportingUtilsTests
    {
        private const string MsgHex = "9a02221a200102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2032270a0b68656c6c6f20776f726c64120764726f707065648a010baa010161b20101622a0178f001070a04636f6e76";
        private const string FilteredHex = "0a04636f6e76321b0a0b68656c6c6f20776f726c648a0108aa010161b2010162f00107";

        private static byte[] Msg => Hex(MsgHex);

        private static string TokenHex(BinaryNode? node)
        {
            Assert.That(node, Is.Not.Null);
            Assert.That(node!.tag, Is.EqualTo("reporting"));
            var child = ((BinaryNode[])node.content)[0];
            Assert.That(child.tag, Is.EqualTo("reporting_token"));
            Assert.That(child.attrs["v"], Is.EqualTo("2"));
            return ToHex((byte[])child.content);
        }

        [Test]
        public void FilteredContent_KeepsOnlyReportableFields_SortedByFieldNumber()
        {
            Assert.That(ToHex(ReportingUtils.ExtractReportingTokenContent(Msg)!), Is.EqualTo(FilteredHex));
        }

        [Test]
        public void Token_MatchesTheBaileysAlgorithm_FromMe()
        {
            var message = Message.Parser.ParseFrom(Msg);
            var key = new MessageKey { Id = "3EB0ABCDEF", FromMe = true, RemoteJid = "27123456789@s.whatsapp.net" };
            Assert.That(TokenHex(ReportingUtils.GetMessageReportingToken(Msg, message, key)), Is.EqualTo("6bdb9f3684658badf37001cb8ef32fe4"));
        }

        [Test]
        public void Token_MatchesTheBaileysAlgorithm_ReceivedInGroup_UsesParticipantAsSender()
        {
            var message = Message.Parser.ParseFrom(Msg);
            var key = new MessageKey { Id = "3EB0ABCDEF", FromMe = false, RemoteJid = "1203630@g.us", Participant = "27999@s.whatsapp.net" };
            Assert.That(TokenHex(ReportingUtils.GetMessageReportingToken(Msg, message, key)), Is.EqualTo("af3329f03b923aea869cbf3ed2f3663f"));
        }

        [Test]
        public void Token_MatchesTheBaileysAlgorithm_SentToGroupParticipant()
        {
            var message = Message.Parser.ParseFrom(Msg);
            var key = new MessageKey { Id = "3EB0ABCDEF", FromMe = true, RemoteJid = "1203630@g.us", Participant = "27999@s.whatsapp.net" };
            Assert.That(TokenHex(ReportingUtils.GetMessageReportingToken(Msg, message, key)), Is.EqualTo("4f3f8fa2730b64f27618fd5809d7e605"));
        }

        [Test]
        public void NoSecretOrNoId_NoToken()
        {
            var noSecret = new Message { Conversation = "hi" };
            var key = new MessageKey { Id = "A", FromMe = true, RemoteJid = "1@s.whatsapp.net" };
            Assert.That(ReportingUtils.GetMessageReportingToken(noSecret.ToByteArray(), noSecret, key), Is.Null);

            var message = Message.Parser.ParseFrom(Msg);
            Assert.That(ReportingUtils.GetMessageReportingToken(Msg, message, new MessageKey { Id = "", FromMe = true, RemoteJid = "1@s.whatsapp.net" }), Is.Null);
        }

        [Test]
        public void NoReportableContent_NoToken()
        {
            // only a messageContextInfo (field 35, not reportable)
            var message = new Message { MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(new byte[32]) } };
            var key = new MessageKey { Id = "A", FromMe = true, RemoteJid = "1@s.whatsapp.net" };
            Assert.That(ReportingUtils.GetMessageReportingToken(message.ToByteArray(), message, key), Is.Null);
        }

        [Test]
        public void MalformedProtobuf_NoToken()
        {
            Assert.That(ReportingUtils.ExtractReportingTokenContent([0x0a, 0x7f, 0x01]), Is.Null, "length past the end");
            Assert.That(ReportingUtils.ExtractReportingTokenContent([0x0b]), Is.Null, "group wire type");
        }

        [Test]
        public void ShouldIncludeReportingToken_ExcludesReactionsEventResponsesAndPollVotes()
        {
            Assert.That(ReportingUtils.ShouldIncludeReportingToken(new Message { Conversation = "x" }), Is.True);
            Assert.That(ReportingUtils.ShouldIncludeReportingToken(new Message { ReactionMessage = new ReactionMessage() }), Is.False);
            Assert.That(ReportingUtils.ShouldIncludeReportingToken(new Message { EncReactionMessage = new EncReactionMessage() }), Is.False);
            Assert.That(ReportingUtils.ShouldIncludeReportingToken(new Message { EncEventResponseMessage = new EncEventResponseMessage() }), Is.False);
            Assert.That(ReportingUtils.ShouldIncludeReportingToken(new Message { PollUpdateMessage = new PollUpdateMessage() }), Is.False);
        }

        [Test]
        public async Task GeneratedMessages_GetASecret_ExceptReactions()
        {
            var text = await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "hi" });
            Assert.That(text.MessageContextInfo?.MessageSecret.Length, Is.EqualTo(32));

            var reaction = await MessageUtil.GenerateWAMessageContent(new ReactMessageContent
            {
                Key = new MessageKey { Id = "A", RemoteJid = "1@s.whatsapp.net" },
                ReactText = "x"
            });
            Assert.That(reaction.MessageContextInfo, Is.Null);
        }
    }
}
