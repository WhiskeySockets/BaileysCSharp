using System.Text.Json;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types.Newsletters;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;

namespace BaileysCSharp.Tests.Socket
{
    public class NewsletterFixTests
    {
        private const string MetadataJson = "{\"data\":{\"xwa2_newsletter\":{\"id\":\"120363414189739861@newsletter\",\"state\":{\"type\":\"ACTIVE\"},\"thread_metadata\":{\"creation_time\":\"1796460943\",\"description\":{\"id\":\"1796460943000000\",\"text\":\"\",\"update_time\":\"1796460943000000\"},\"handle\":null,\"invite\":\"0029VbEKthY35fM5B8jXgF2a\",\"name\":{\"id\":\"1796460943040650\",\"text\":\"AnvilStudio\",\"update_time\":\"1796460943040650\"},\"picture\":{\"direct_path\":\"\",\"id\":\"1796461360853424\",\"type\":\"IMAGE\"},\"preview\":{\"direct_path\":\"\",\"id\":\"1796461360853425\",\"type\":\"PREVIEW\"},\"settings\":{\"reaction_codes\":{\"value\":\"ALL\"}},\"subscribers_count\":\"0\",\"verification\":\"UNVERIFIED\"},\"viewer_metadata\":{\"mute\":\"ON\",\"role\":\"OWNER\"}}}}";

        private static NewsletterMetaData Metadata()
            => JsonSerializer.Deserialize<QueryNewsletterResult>(MetadataJson)!.Data!.Xwa2Newsletter;

        [Test]
        public void Metadata_RealResponse_ExposesViewerAndThreadFields()
        {
            var m = Metadata();
            Assert.That(m.Id, Is.EqualTo("120363414189739861@newsletter"));
            Assert.That(m.State.Type, Is.EqualTo("ACTIVE"));
            Assert.That(m.Role, Is.EqualTo("OWNER"));
            Assert.That(m.Mute, Is.EqualTo("ON"));
            Assert.That(m.CreationTime, Is.EqualTo(1796460943L));
            Assert.That(m.Thread.Picture.Id, Is.EqualTo("1796461360853424"));
            Assert.That(m.Thread.Preview.Type, Is.EqualTo("PREVIEW"));
            Assert.That(m.Thread.Invite, Is.EqualTo("0029VbEKthY35fM5B8jXgF2a"));
            Assert.That(m.Thread.Name.Text, Is.EqualTo("AnvilStudio"));
            Assert.That(m.Subscribers, Is.EqualTo(0L));
            Assert.That(m.Thread.Verification, Is.EqualTo("UNVERIFIED"));
            Assert.That(m.ReactionCodes, Is.EqualTo("ALL"));
            Assert.That(m.Thread.Handle, Is.Null);
        }

        [Test]
        public void Metadata_Variables_AreTheBaileysV7Ones()
        {
            var json = NewsletterSocket.SerializeNewsletterVariables(NewsletterSocket.BuildNewsletterMetadataVariables("abc", NewsletterMetaDataType.INVITE));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.That(root.GetProperty("fetch_creation_time").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("fetch_full_image").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("fetch_viewer_metadata").GetBoolean(), Is.True);
            var input = root.GetProperty("input");
            Assert.That(input.GetProperty("key").GetString(), Is.EqualTo("abc"));
            Assert.That(input.GetProperty("type").GetString(), Is.EqualTo("INVITE"));
            Assert.That(input.TryGetProperty("view_role", out _), Is.False);
        }

        [Test]
        public void Subscribers_ComesFromThreadMetadata()
        {
            Assert.That(NewsletterSocket.SubscribersFromMetadata(Metadata()).Subscribers, Is.EqualTo(0));
            var m = Metadata();
            m.Thread.SubscribersCount = "1234";
            Assert.That(NewsletterSocket.SubscribersFromMetadata(m), Is.EqualTo(new NewsletterSubscribersResult(1234)));
            Assert.Throws<Boom>(() => NewsletterSocket.SubscribersFromMetadata(null));
        }

        [Test]
        public void FetchMessages_NodeShape_Jid()
        {
            var n = NewsletterSocket.BuildNewsletterFetchMessagesNode("jid", "1@newsletter", 5, null, null, "t1");
            Assert.That(n.tag, Is.EqualTo("iq"));
            Assert.That(n.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["id"] = "t1", ["type"] = "get", ["to"] = "@s.whatsapp.net", ["xmlns"] = "newsletter" }));
            var child = ((BinaryNode[])n.content)[0];
            Assert.That(child.tag, Is.EqualTo("messages"));
            Assert.That(child.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["type"] = "jid", ["jid"] = "1@newsletter", ["count"] = "5" }));
        }

        [Test]
        public void FetchMessages_NodeShape_InviteBeforeAfter()
        {
            var n = NewsletterSocket.BuildNewsletterFetchMessagesNode("invite", "CODE", 3, 50, 7, "t");
            var child = ((BinaryNode[])n.content)[0];
            Assert.That(child.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["type"] = "invite", ["key"] = "CODE", ["count"] = "3", ["before"] = "50", ["after"] = "7" }));
        }

        [Test]
        public void FetchUpdates_NodeShape()
        {
            var n = NewsletterSocket.BuildNewsletterFetchUpdatesNode("1@newsletter", 10, 4, 0, "t");
            Assert.That(n.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["id"] = "t", ["type"] = "get", ["xmlns"] = "newsletter", ["to"] = "1@newsletter" }));
            var child = ((BinaryNode[])n.content)[0];
            Assert.That(child.tag, Is.EqualTo("message_updates"));
            Assert.That(child.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["count"] = "10", ["after"] = "4", ["since"] = "0" }));
        }

        [Test]
        public void ParseFetchedMessages_DecodesAttributesReactionsAndPlaintext()
        {
            var plain = new Proto.Message { Conversation = "hello" }.ToByteArray();
            var msg = new BinaryNode("message")
            {
                attrs = { ["server_id"] = "100", ["id"] = "BAE5021996DC9A22", ["type"] = "text", ["t"] = "1796461200", ["is_sender"] = "true" },
                content = new[]
                {
                    new BinaryNode("reactions") { content = new[] { new BinaryNode("reaction") { attrs = { ["code"] = "👍", ["count"] = "1" } } } },
                    new BinaryNode("plaintext") { content = plain },
                },
            };
            var bad = new BinaryNode("message") { attrs = { ["server_id"] = "101" }, content = new[] { new BinaryNode("plaintext") { content = new byte[] { 0xff, 0xff } } } };
            var result = new BinaryNode("iq") { content = new[] { new BinaryNode("messages") { attrs = { ["jid"] = "1@newsletter" }, content = new[] { msg, bad } } } };

            var list = NewsletterFetchParser.ParseFetchedMessages(result);
            Assert.That(list, Has.Count.EqualTo(2));
            Assert.That(list[0].Id, Is.EqualTo("BAE5021996DC9A22"));
            Assert.That(list[0].ServerId, Is.EqualTo("100"));
            Assert.That(list[0].Type, Is.EqualTo("text"));
            Assert.That(list[0].Timestamp, Is.EqualTo(1796461200L));
            Assert.That(list[0].IsSender, Is.True);
            Assert.That(list[0].Reactions, Is.EqualTo(new[] { new NewsletterFetchedReaction("👍", 1) }));
            Assert.That(list[0].Message!.Conversation, Is.EqualTo("hello"));
            Assert.That(list[1].Message, Is.Null);
            Assert.That(NewsletterFetchParser.ParseFetchedMessages(null), Is.Empty);
        }
    }
}
