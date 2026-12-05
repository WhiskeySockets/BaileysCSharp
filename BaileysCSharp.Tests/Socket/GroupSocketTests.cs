using System.Text;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>groups.ts fixes: member_add_mode wire value, description prev from descId, groupFetchAllParticipating.</summary>
    public class GroupSocketTests
    {
        private static BinaryNode[] Kids(BinaryNode n) => (BinaryNode[])n.content;

        [TestCase(MemberAddMode.Admin_Add, "admin_add")]
        [TestCase(MemberAddMode.All_Member_Add, "all_member_add")]
        public void MemberAddMode_SendsTheWireValue(MemberAddMode mode, string wire)
        {
            var node = GroupSocket.BuildGroupMemberAddModeNode(mode);
            Assert.That(node.tag, Is.EqualTo("member_add_mode"));
            Assert.That(Encoding.UTF8.GetString((byte[])node.content), Is.EqualTo(wire));
        }

        [Test]
        public void UpdateDescription_UsesPrevAndNewId()
        {
            var node = GroupSocket.BuildGroupUpdateDescriptionNode("hello", "PREVID", "NEWID");
            Assert.That(node.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["id"] = "NEWID", ["prev"] = "PREVID" }));
            Assert.That(Encoding.UTF8.GetString((byte[])Kids(node)[0].content), Is.EqualTo("hello"));
        }

        [Test]
        public void UpdateDescription_EmptyDeletes_AndOmitsPrevWhenUnknown()
        {
            var node = GroupSocket.BuildGroupUpdateDescriptionNode("", null, "NEWID");
            Assert.That(node.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["delete"] = "true" }));
            Assert.That(node.content, Is.Null);
        }

        [Test]
        public void FetchAllParticipating_NodeShape()
        {
            var iq = GroupSocket.BuildGroupFetchAllParticipatingNode();
            Assert.That(iq.tag, Is.EqualTo("iq"));
            Assert.That(iq.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = "@g.us", ["xmlns"] = "w:g2", ["type"] = "get" }));
            var participating = Kids(iq).Single();
            Assert.That(participating.tag, Is.EqualTo("participating"));
            Assert.That(Kids(participating).Select(c => c.tag), Is.EqualTo(new[] { "participants", "description" }));
        }

        private static BinaryNode GroupNode(string id, string subject) => new()
        {
            tag = "group",
            attrs = { ["id"] = id, ["subject"] = subject, ["creation"] = "1700000000", ["creator"] = "27111@s.whatsapp.net" },
            content = new[] { new BinaryNode { tag = "participant", attrs = { ["jid"] = "27111@s.whatsapp.net", ["type"] = "superadmin" } } },
        };

        [Test]
        public void ParseAllParticipatingGroups_KeysById()
        {
            var result = new BinaryNode
            {
                tag = "iq",
                content = new[] { new BinaryNode { tag = "groups", content = new[] { GroupNode("120363111111111111", "One"), GroupNode("120363222222222222", "Two") } } },
            };
            var data = GroupSocket.ParseAllParticipatingGroups(result);
            Assert.That(data.Keys, Is.EqualTo(new[] { "120363111111111111@g.us", "120363222222222222@g.us" }));
            Assert.That(data["120363222222222222@g.us"].Subject, Is.EqualTo("Two"));
        }

        [Test]
        public void ParseAllParticipatingGroups_WithoutGroups_IsEmpty()
        {
            Assert.That(GroupSocket.ParseAllParticipatingGroups(new BinaryNode { tag = "iq" }), Is.Empty);
        }
    }
}
