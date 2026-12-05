using System.Text;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Business;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>M7 part A: communities (communities.ts) and business (business.ts, Utils/business.ts, chats.ts getBusinessProfile).</summary>
    public class M7PartATests
    {
        private const string MeId = "27000000001:3@s.whatsapp.net";
        private const string CommunityJid = "120363111111111111@g.us";
        private const string GroupJid = "120363222222222222@g.us";

        // ---------------------------------------------------------------- helpers

        private static BinaryNode N(string tag, Dictionary<string, string>? attrs = null, object? content = null)
        {
            var node = new BinaryNode(tag);
            if (attrs != null) node.attrs = attrs;
            if (content != null) node.content = content;
            return node;
        }

        private static BinaryNode Text(string tag, string value) => N(tag, null, Encoding.UTF8.GetBytes(value));

        private static BinaryNode Kids(string tag, Dictionary<string, string>? attrs, params BinaryNode[] children) => N(tag, attrs, children);

        private static Dictionary<string, string> A(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

        private static BinaryNode Child(BinaryNode node, string tag) => ((BinaryNode[])node.content).Single(c => c.tag == tag);

        private static BinaryNode[] Children(BinaryNode node) => (BinaryNode[])node.content;

        private static string Str(object content) => content is byte[] b ? Encoding.UTF8.GetString(b) : (string)content;

        private static void AssertIq(BinaryNode iq, string to, string type, string xmlns)
        {
            Assert.That(iq.tag, Is.EqualTo("iq"));
            Assert.That(iq.attrs, Is.EquivalentTo(A(("to", to), ("type", type), ("xmlns", xmlns))));
        }

        // ================================================================ layer order

        [Test]
        public void LayerOrder_CommunitiesIsOnTopOfBusiness_AndWASocketIsTheCommunitiesSocket()
        {
            Assert.That(typeof(MessagesReceiveSocket).BaseType, Is.EqualTo(typeof(MessagesSendSocket)));
            Assert.That(typeof(BusinessSocket).BaseType, Is.EqualTo(typeof(MessagesReceiveSocket)));
            Assert.That(typeof(CommunitiesSocket).BaseType, Is.EqualTo(typeof(BusinessSocket)));
            Assert.That(typeof(CommunitiesSocket).IsAbstract, Is.True);
            Assert.That(typeof(WASocket).BaseType, Is.EqualTo(typeof(CommunitiesSocket)));
            Assert.That(typeof(WASocket).GetMethod("CommunityCreate"), Is.Not.Null);
            Assert.That(typeof(WASocket).GetMethod("GetCatalog"), Is.Not.Null);
            Assert.That(typeof(WASocket).GetMethod("GetBusinessProfile"), Is.Not.Null);
            Assert.That(typeof(WASocket).GetMethod("NewsletterFollow"), Is.Not.Null);
        }

        // ================================================================ communities: node shapes

        [Test]
        public void CommunityMetadata_IsAnInteractiveQuery()
        {
            var iq = CommunitiesSocket.BuildCommunityMetadataNode(CommunityJid);
            AssertIq(iq, CommunityJid, "get", "w:g2");
            Assert.That(Child(iq, "query").attrs, Is.EquivalentTo(A(("request", "interactive"))));
        }

        [Test]
        public void CommunityFetchAllParticipating_AsksForParticipantsAndDescription()
        {
            var iq = CommunitiesSocket.BuildCommunityFetchAllParticipatingNode();
            AssertIq(iq, "@g.us", "get", "w:g2");
            var participating = Child(iq, "participating");
            Assert.That(Children(participating).Select(c => c.tag), Is.EqualTo(new[] { "participants", "description" }));
        }

        [Test]
        public void CommunityCreate_CarriesTheDescriptionAndTheCommunityFlags()
        {
            var iq = CommunitiesSocket.BuildCommunityCreateNode("My community", "About us", "BAE5ABCDEF12");
            AssertIq(iq, "@g.us", "set", "w:g2");
            var create = Child(iq, "create");
            Assert.That(create.attrs, Is.EquivalentTo(A(("subject", "My community"))));
            Assert.That(Children(create).Select(c => c.tag), Is.EqualTo(new[] { "description", "parent", "allow_non_admin_sub_group_creation", "create_general_chat" }));

            var description = Child(create, "description");
            Assert.That(description.attrs, Is.EquivalentTo(A(("id", "BAE5ABCDEF12"))));
            Assert.That(Child(description, "body").content, Is.EqualTo(Encoding.UTF8.GetBytes("About us")));
            Assert.That(Child(create, "parent").attrs, Is.EquivalentTo(A(("default_membership_approval_mode", "request_required"))));
        }

        [Test]
        public void CommunityCreate_WithoutBody_SendsAnEmptyBody()
        {
            var create = Child(CommunitiesSocket.BuildCommunityCreateNode("S", null, "ID"), "create");
            Assert.That((byte[])Child(Child(create, "description"), "body").content, Is.Empty);
        }

        [Test]
        public void CommunityCreateGroup_ListsParticipantsThenTheLinkedParent()
        {
            var iq = CommunitiesSocket.BuildCommunityCreateGroupNode("Sub", ["27111@s.whatsapp.net", "27222@s.whatsapp.net"], CommunityJid, "3EB0KEY");
            AssertIq(iq, "@g.us", "set", "w:g2");
            var create = Child(iq, "create");
            Assert.That(create.attrs, Is.EquivalentTo(A(("subject", "Sub"), ("key", "3EB0KEY"))));
            var kids = Children(create);
            Assert.That(kids.Select(c => c.tag), Is.EqualTo(new[] { "participant", "participant", "linked_parent" }));
            Assert.That(kids[0].attrs["jid"], Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(kids[2].attrs, Is.EquivalentTo(A(("jid", CommunityJid))));
        }

        [Test]
        public void CommunityLeave_NamesTheCommunity()
        {
            var iq = CommunitiesSocket.BuildCommunityLeaveNode(CommunityJid);
            AssertIq(iq, "@g.us", "set", "w:g2");
            var leave = Child(iq, "leave");
            Assert.That(leave.attrs, Is.Empty);
            Assert.That(Child(leave, "community").attrs, Is.EquivalentTo(A(("id", CommunityJid))));
        }

        [Test]
        public void CommunityUpdateSubject_SendsTheSubjectAsBytes()
        {
            var iq = CommunitiesSocket.BuildCommunityUpdateSubjectNode(CommunityJid, "New name");
            AssertIq(iq, CommunityJid, "set", "w:g2");
            Assert.That(Child(iq, "subject").content, Is.EqualTo(Encoding.UTF8.GetBytes("New name")));
        }

        [Test]
        public void CommunityLinkGroup_AndUnlinkGroup_GoToTheParent()
        {
            var link = CommunitiesSocket.BuildCommunityLinkGroupNode(GroupJid, CommunityJid);
            AssertIq(link, CommunityJid, "set", "w:g2");
            var linkNode = Child(Child(link, "links"), "link");
            Assert.That(linkNode.attrs, Is.EquivalentTo(A(("link_type", "sub_group"))));
            Assert.That(Child(linkNode, "group").attrs, Is.EquivalentTo(A(("jid", GroupJid))));

            var unlink = CommunitiesSocket.BuildCommunityUnlinkGroupNode(GroupJid, CommunityJid);
            AssertIq(unlink, CommunityJid, "set", "w:g2");
            var unlinkNode = Child(unlink, "unlink");
            Assert.That(unlinkNode.attrs, Is.EquivalentTo(A(("unlink_type", "sub_group"))));
            Assert.That(Child(unlinkNode, "group").attrs, Is.EquivalentTo(A(("jid", GroupJid))));
        }

        [Test]
        public void CommunityLinkedGroups_AsksForSubGroups()
        {
            var iq = CommunitiesSocket.BuildCommunityLinkedGroupsNode(CommunityJid);
            AssertIq(iq, CommunityJid, "get", "w:g2");
            Assert.That(Child(iq, "sub_groups").attrs, Is.Empty);
        }

        [Test]
        public void CommunityRequestParticipants_ListAndUpdateNodes()
        {
            var list = CommunitiesSocket.BuildCommunityRequestParticipantsListNode(CommunityJid);
            AssertIq(list, CommunityJid, "get", "w:g2");
            Assert.That(Child(list, "membership_approval_requests").attrs, Is.Empty);

            var update = CommunitiesSocket.BuildCommunityRequestParticipantsUpdateNode(CommunityJid, ["27111@s.whatsapp.net", "27222@s.whatsapp.net"], "approve");
            AssertIq(update, CommunityJid, "set", "w:g2");
            var action = Child(Child(update, "membership_requests_action"), "approve");
            Assert.That(Children(action).Select(p => p.attrs["jid"]), Is.EqualTo(new[] { "27111@s.whatsapp.net", "27222@s.whatsapp.net" }));
            Assert.That(Children(action).All(p => p.tag == "participant"), Is.True);
        }

        [TestCase(ParticipantAction.Add, "add", false)]
        [TestCase(ParticipantAction.Remove, "remove", true)]
        [TestCase(ParticipantAction.Promote, "promote", false)]
        [TestCase(ParticipantAction.Demote, "demote", false)]
        public void CommunityParticipantsUpdate_RemoveAlsoRemovesFromLinkedGroups(ParticipantAction action, string tag, bool linked)
        {
            var iq = CommunitiesSocket.BuildCommunityParticipantsUpdateNode(CommunityJid, ["27111@s.whatsapp.net"], action);
            AssertIq(iq, CommunityJid, "set", "w:g2");
            var node = Child(iq, tag);
            Assert.That(node.attrs, linked ? Is.EquivalentTo(A(("linked_groups", "true"))) : Is.Empty);
            Assert.That(Child(node, "participant").attrs, Is.EquivalentTo(A(("jid", "27111@s.whatsapp.net"))));
        }

        [Test]
        public void CommunityUpdateDescription_SetsANewDescriptionWithThePreviousId()
        {
            var iq = CommunitiesSocket.BuildCommunityUpdateDescriptionNode(CommunityJid, "Hello", "OLDID", "NEWID");
            AssertIq(iq, CommunityJid, "set", "w:g2");
            var description = Child(iq, "description");
            Assert.That(description.attrs, Is.EquivalentTo(A(("id", "NEWID"), ("prev", "OLDID"))));
            Assert.That(Child(description, "body").content, Is.EqualTo(Encoding.UTF8.GetBytes("Hello")));
        }

        [TestCase(null)]
        [TestCase("")]
        public void CommunityUpdateDescription_WithoutText_DeletesIt(string? text)
        {
            var description = Child(CommunitiesSocket.BuildCommunityUpdateDescriptionNode(CommunityJid, text, "OLDID", "NEWID"), "description");
            Assert.That(description.attrs, Is.EquivalentTo(A(("delete", "true"), ("prev", "OLDID"))));
            Assert.That(description.content, Is.Null);
        }

        [Test]
        public void CommunityUpdateDescription_WithoutPreviousId_OmitsPrev()
        {
            var description = Child(CommunitiesSocket.BuildCommunityUpdateDescriptionNode(CommunityJid, "x", null, "NEWID"), "description");
            Assert.That(description.attrs, Is.EquivalentTo(A(("id", "NEWID"))));
        }

        [Test]
        public void CommunityInviteNodes()
        {
            var get = CommunitiesSocket.BuildCommunityInviteCodeNode(CommunityJid);
            AssertIq(get, CommunityJid, "get", "w:g2");
            Assert.That(Child(get, "invite").attrs, Is.Empty);

            var revoke = CommunitiesSocket.BuildCommunityRevokeInviteNode(CommunityJid);
            AssertIq(revoke, CommunityJid, "set", "w:g2");
            Assert.That(Child(revoke, "invite").attrs, Is.Empty);

            var accept = CommunitiesSocket.BuildCommunityAcceptInviteNode("CODE123");
            AssertIq(accept, "@g.us", "set", "w:g2");
            Assert.That(Child(accept, "invite").attrs, Is.EquivalentTo(A(("code", "CODE123"))));

            var info = CommunitiesSocket.BuildCommunityGetInviteInfoNode("CODE123");
            AssertIq(info, "@g.us", "get", "w:g2");
            Assert.That(Child(info, "invite").attrs, Is.EquivalentTo(A(("code", "CODE123"))));
        }

        [Test]
        public void CommunityRevokeInviteV4_NamesTheInvitedParticipant()
        {
            var iq = CommunitiesSocket.BuildCommunityRevokeInviteV4Node(CommunityJid, "27111@s.whatsapp.net");
            AssertIq(iq, CommunityJid, "set", "w:g2");
            var revoke = Child(iq, "revoke");
            Assert.That(revoke.attrs, Is.Empty);
            Assert.That(Child(revoke, "participant").attrs, Is.EquivalentTo(A(("jid", "27111@s.whatsapp.net"))));
        }

        [Test]
        public void CommunityAcceptInviteV4_GoesToTheInvitedGroupWithCodeExpirationAndAdmin()
        {
            var invite = new GroupInviteMessage { GroupJid = CommunityJid, InviteCode = "CODE", InviteExpiration = 1_900_000_000 };
            var iq = CommunitiesSocket.BuildCommunityAcceptInviteV4Node(invite, "27111@s.whatsapp.net");
            AssertIq(iq, CommunityJid, "set", "w:g2");
            Assert.That(Child(iq, "accept").attrs, Is.EquivalentTo(A(("code", "CODE"), ("expiration", "1900000000"), ("admin", "27111@s.whatsapp.net"))));
        }

        [Test]
        public void CommunityToggleEphemeral_SendsTheExpirationOrNotEphemeral()
        {
            var on = CommunitiesSocket.BuildCommunityToggleEphemeralNode(CommunityJid, 604800);
            AssertIq(on, CommunityJid, "set", "w:g2");
            Assert.That(Child(on, "ephemeral").attrs, Is.EquivalentTo(A(("expiration", "604800"))));

            var off = CommunitiesSocket.BuildCommunityToggleEphemeralNode(CommunityJid, 0);
            Assert.That(Child(off, "not_ephemeral").attrs, Is.Empty);
            Assert.That(Children(off).Select(c => c.tag), Is.EqualTo(new[] { "not_ephemeral" }));
        }

        [TestCase(GroupSetting.Announcement, "announcement")]
        [TestCase(GroupSetting.Not_Announcement, "not_announcement")]
        [TestCase(GroupSetting.Locked, "locked")]
        [TestCase(GroupSetting.Unlocked, "unlocked")]
        public void CommunitySettingUpdate_UsesTheSettingAsTheTag(GroupSetting setting, string tag)
        {
            var iq = CommunitiesSocket.BuildCommunitySettingUpdateNode(CommunityJid, setting);
            AssertIq(iq, CommunityJid, "set", "w:g2");
            Assert.That(Children(iq).Select(c => c.tag), Is.EqualTo(new[] { tag }));
            Assert.That(Child(iq, tag).attrs, Is.Empty);
        }

        [TestCase(MemberAddMode.Admin_Add, "admin_add")]
        [TestCase(MemberAddMode.All_Member_Add, "all_member_add")]
        public void CommunityMemberAddMode_SendsTheModeAsTheContent(MemberAddMode mode, string wire)
        {
            var iq = CommunitiesSocket.BuildCommunityMemberAddModeNode(CommunityJid, mode);
            AssertIq(iq, CommunityJid, "set", "w:g2");
            Assert.That(Child(iq, "member_add_mode").content, Is.EqualTo(wire));
        }

        [TestCase(MembershipApprovalMode.On, "on")]
        [TestCase(MembershipApprovalMode.Off, "off")]
        public void CommunityJoinApprovalMode_SetsTheCommunityJoinState(MembershipApprovalMode mode, string state)
        {
            var iq = CommunitiesSocket.BuildCommunityJoinApprovalModeNode(CommunityJid, mode);
            AssertIq(iq, CommunityJid, "set", "w:g2");
            var join = Child(Child(iq, "membership_approval_mode"), "community_join");
            Assert.That(join.attrs, Is.EquivalentTo(A(("state", state))));
        }

        // ================================================================ communities: result parsing

        private static BinaryNode CommunityNode(string id = "120363111111111111") => Kids("community",
            A(("id", id), ("subject", "Neighbours"), ("s_o", "27111@s.whatsapp.net"), ("s_t", "1700000100"), ("creation", "1700000000"), ("creator", "27111:5@s.whatsapp.net")),
            Kids("description", A(("id", "DESC1")), Text("body", "All the news")),
            N("parent", A(("default_membership_approval_mode", "request_required"))),
            N("default_sub_community"),
            N("locked"),
            N("announcement"),
            N("membership_approval_mode"),
            Text("member_add_mode", "all_member_add"),
            N("ephemeral", A(("expiration", "86400"))),
            Text("addressing_mode", "lid"),
            N("participant", A(("jid", "27111@s.whatsapp.net"), ("type", "superadmin"))),
            N("participant", A(("jid", "27222@s.whatsapp.net"))));

        [Test]
        public void ExtractCommunityMetadata_ParsesTheCommunityFields()
        {
            var meta = CommunityUtils.ExtractCommunityMetadata(Kids("iq", null, CommunityNode()));

            Assert.That(meta.ID, Is.EqualTo(CommunityJid));
            Assert.That(meta.Subject, Is.EqualTo("Neighbours"));
            Assert.That(meta.SubjectOwner, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(meta.SubjectTime, Is.EqualTo(1700000100UL));
            Assert.That(meta.Creation, Is.EqualTo(1700000000UL));
            Assert.That(meta.Owner, Is.EqualTo("27111@s.whatsapp.net"), "the creator is normalized (device removed)");
            Assert.That(meta.Desc, Is.EqualTo("All the news"));
            Assert.That(meta.DescID, Is.EqualTo("DESC1"));
            Assert.That(meta.IsCommunity, Is.True);
            Assert.That(meta.IsCommunityAnnounce, Is.True);
            Assert.That(meta.Restrict, Is.True);
            Assert.That(meta.Announce, Is.True);
            Assert.That(meta.JoinApprovalMode, Is.True);
            Assert.That(meta.MemberAddMode, Is.True);
            Assert.That(meta.EphemeralDuration, Is.EqualTo(86400UL));
            Assert.That(meta.AddressingMode, Is.EqualTo("lid"));
            Assert.That(meta.Size, Is.EqualTo(2UL));
            Assert.That(meta.Participants.Select(p => (p.ID, p.ParticipantType)),
                Is.EqualTo(new (string, string?)[] { ("27111@s.whatsapp.net", "superadmin"), ("27222@s.whatsapp.net", null) }));
            Assert.That(meta.LinkedParent, Is.Null);
        }

        [Test]
        public void ExtractCommunityMetadata_AGroupInACommunity_HasALinkedParentAndIsNoCommunity()
        {
            var node = Kids("community", A(("id", "120363222222222222@g.us"), ("subject", "Sub")),
                N("linked_parent", A(("jid", CommunityJid))));
            var meta = CommunityUtils.ExtractCommunityMetadata(Kids("iq", null, node));

            Assert.That(meta.ID, Is.EqualTo(GroupJid), "an id that already has a server is kept");
            Assert.That(meta.LinkedParent, Is.EqualTo(CommunityJid));
            Assert.That(meta.IsCommunity, Is.False);
            Assert.That(meta.IsCommunityAnnounce, Is.False);
            Assert.That(meta.MemberAddMode, Is.False);
            Assert.That(meta.Owner, Is.Null);
            Assert.That(meta.EphemeralDuration, Is.Null);
            Assert.That(meta.Desc, Is.Null);
            Assert.That(meta.SubjectTime, Is.EqualTo(0UL));
        }

        [Test]
        public void ExtractCommunityMetadata_WithoutCommunityOrGroupNode_IsABoom()
        {
            Assert.Throws<Boom>(() => CommunityUtils.ExtractCommunityMetadata(Kids("iq", null, N("sub_groups"))));
        }

        private static BinaryNode GroupShapedCommunity(string id = "120363111111111111") => Kids("group",
            A(("id", id), ("subject", "Neighbours"), ("creator", "27111@s.whatsapp.net"), ("creation", "1700000000"), ("addressing_mode", "lid")),
            N("parent", A(("default_membership_approval_mode", "request_required"))),
            N("default_sub_community"),
            N("participant", A(("jid", "111@lid"), ("phone_number", "27111@s.whatsapp.net"), ("type", "superadmin"))),
            N("participant", A(("jid", "222@lid"))));

        [Test]
        public void ExtractCommunityMetadata_AGroupNode_IsParsedAsGroupMetadata()
        {
            var meta = CommunityUtils.ExtractCommunityMetadata(Kids("iq", null, GroupShapedCommunity()));

            Assert.That(meta.ID, Is.EqualTo(CommunityJid));
            Assert.That(meta.Subject, Is.EqualTo("Neighbours"));
            Assert.That(meta.IsCommunity, Is.True);
            Assert.That(meta.IsCommunityAnnounce, Is.True);
            Assert.That(meta.AddressingMode, Is.EqualTo("lid"));
            Assert.That(meta.Size, Is.EqualTo(2UL));
            Assert.That(meta.Participants[0].PhoneNumber, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(meta.Participants[0].ParticipantType, Is.EqualTo("superadmin"));
        }

        [Test]
        public void ExtractCommunityMetadata_AGroupNodeWithLinkedParent_IsASubGroup()
        {
            var node = Kids("group", A(("id", "120363222222222222")), N("linked_parent", A(("jid", CommunityJid))));
            var meta = CommunityUtils.ExtractCommunityMetadata(Kids("iq", null, node));
            Assert.That(meta.LinkedParent, Is.EqualTo(CommunityJid));
            Assert.That(meta.IsCommunity, Is.False);
        }

        [Test]
        public void ParseAllParticipatingCommunities_FromGroups_KeepsOnlyCommunityParents()
        {
            var plain = Kids("group", A(("id", "120363444444444444"), ("subject", "Plain")));
            var sub = Kids("group", A(("id", "120363555555555555")), N("linked_parent", A(("jid", CommunityJid))));
            var result = Kids("iq", A(("type", "result")),
                Kids("groups", null, plain, GroupShapedCommunity("120363111111111111"), sub));
            var data = CommunitiesSocket.ParseAllParticipatingCommunities(result);

            Assert.That(data.Keys, Is.EqualTo(new[] { CommunityJid }));
            Assert.That(data[CommunityJid].IsCommunity, Is.True);
        }

        [Test]
        public void ParseAllParticipatingCommunities_KeysTheCommunitiesById()
        {
            var result = Kids("iq", A(("type", "result")),
                Kids("communities", null, CommunityNode("120363111111111111"), CommunityNode("120363333333333333")));
            var data = CommunitiesSocket.ParseAllParticipatingCommunities(result);

            Assert.That(data.Keys, Is.EqualTo(new[] { "120363111111111111@g.us", "120363333333333333@g.us" }));
            Assert.That(data[CommunityJid].Subject, Is.EqualTo("Neighbours"));
        }

        [Test]
        public void ParseAllParticipatingCommunities_WithoutCommunities_IsEmpty()
        {
            Assert.That(CommunitiesSocket.ParseAllParticipatingCommunities(Kids("iq", null, N("groups"))), Is.Empty);
        }

        [Test]
        public void ParseLinkedGroups_ReadsTheSubGroups()
        {
            var result = Kids("iq", null, Kids("sub_groups", null,
                N("group", A(("id", "120363222222222222"), ("subject", "Announcements"), ("creation", "1700000000"), ("creator", "27111:5@s.whatsapp.net"), ("size", "42"))),
                N("group", A(("id", "120363444444444444")))));
            var groups = CommunitiesSocket.ParseLinkedGroups(result);

            Assert.That(groups, Has.Count.EqualTo(2));
            Assert.That(groups[0].Id, Is.EqualTo(GroupJid));
            Assert.That(groups[0].Subject, Is.EqualTo("Announcements"));
            Assert.That(groups[0].Creation, Is.EqualTo(1700000000L));
            Assert.That(groups[0].Owner, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(groups[0].Size, Is.EqualTo(42L));
            Assert.That(groups[1].Subject, Is.EqualTo(""));
            Assert.That(groups[1].Creation, Is.Null);
            Assert.That(groups[1].Owner, Is.Null);
            Assert.That(groups[1].Size, Is.Null);
        }

        [Test]
        public void ParseLinkedGroups_WithoutSubGroups_IsEmpty()
        {
            Assert.That(CommunitiesSocket.ParseLinkedGroups(Kids("iq", null)), Is.Empty);
        }

        [Test]
        public void ParseRequestParticipantsList_ReturnsTheRequestAttributes()
        {
            var result = Kids("iq", null, Kids("membership_approval_requests", null,
                N("membership_approval_request", A(("jid", "27111@s.whatsapp.net"), ("request_method", "invite_link"), ("request_time", "1700000000")))));
            var list = CommunitiesSocket.ParseRequestParticipantsList(result);

            Assert.That(list, Has.Count.EqualTo(1));
            Assert.That(list[0], Is.EquivalentTo(A(("jid", "27111@s.whatsapp.net"), ("request_method", "invite_link"), ("request_time", "1700000000"))));
            Assert.That(CommunitiesSocket.ParseRequestParticipantsList(Kids("iq", null)), Is.Empty);
        }

        [Test]
        public void ParseRequestParticipantsUpdate_UsesTheErrorOr200()
        {
            var result = Kids("iq", null, Kids("membership_requests_action", null, Kids("approve", null,
                N("participant", A(("jid", "27111@s.whatsapp.net"))),
                N("participant", A(("jid", "27222@s.whatsapp.net"), ("error", "409"))))));
            var affected = CommunitiesSocket.ParseRequestParticipantsUpdate(result, "approve");

            Assert.That(affected.Select(a => (a.Jid, a.Status)), Is.EqualTo(new[] { ("27111@s.whatsapp.net", "200"), ("27222@s.whatsapp.net", "409") }));
            Assert.That(affected.All(a => a.Content == null), Is.True);
            Assert.That(CommunitiesSocket.ParseRequestParticipantsUpdate(result, "reject"), Is.Empty);
        }

        [Test]
        public void ParseParticipantsUpdate_UsesTheErrorOr200_AndKeepsTheNode()
        {
            var participant = N("participant", A(("jid", "27111@s.whatsapp.net"), ("error", "403")));
            var result = Kids("iq", null, Kids("remove", null, participant, N("participant", A(("jid", "27222@s.whatsapp.net")))));
            var affected = CommunitiesSocket.ParseParticipantsUpdate(result, ParticipantAction.Remove);

            Assert.That(affected.Select(a => (a.Jid, a.Status)), Is.EqualTo(new[] { ("27111@s.whatsapp.net", "403"), ("27222@s.whatsapp.net", "200") }));
            Assert.That(affected[0].Content, Is.SameAs(participant));
        }

        // ================================================================ communities: accept invite v4 side effects

        private sealed class SocketFixture : IDisposable
        {
            public WASocket Socket { get; }
            public List<MessageEventModel> Upserts { get; } = [];
            public List<IReadOnlyList<MessageUpdate>> Updates { get; } = [];
            private readonly SocketConfig _config;
            private readonly List<IDisposable> _taps = [];

            public SocketFixture()
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MeId, LID = "9000000001:3@lid", Name = "Me" };
                _config = new SocketConfig
                {
                    SessionName = "m7a-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => new FakeTransport(),
                };
                Socket = new WASocket(_config);
                _taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpsert, Upserts.Add));
                _taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpdate, Updates.Add));
            }

            public void Dispose()
            {
                foreach (var tap in _taps) tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task AcceptedInviteV4_WithTheFullKey_ExpiresTheInviteAndUpsertsTheAddStub()
        {
            using var f = new SocketFixture();
            var invite = new GroupInviteMessage { GroupJid = CommunityJid, InviteCode = "CODE", InviteExpiration = 1_900_000_000 };
            var key = new MessageKey { RemoteJid = "27111@s.whatsapp.net", Id = "INVITEMSG", FromMe = false };

            await f.Socket.ApplyAcceptedInviteV4(key, invite);

            Assert.That(f.Updates, Has.Count.EqualTo(1));
            var update = f.Updates[0].Single();
            Assert.That(update.Key.Id, Is.EqualTo("INVITEMSG"));
            Assert.That(update.Update.Message!.GroupInviteMessage.InviteExpiration, Is.EqualTo(0));
            Assert.That(update.Update.Message.GroupInviteMessage.InviteCode, Is.EqualTo(""));
            Assert.That(update.Update.Message.GroupInviteMessage.GroupJid, Is.EqualTo(CommunityJid));
            Assert.That(invite.InviteCode, Is.EqualTo("CODE"), "the original invite message is not mutated");

            Assert.That(f.Upserts, Has.Count.EqualTo(1));
            Assert.That(f.Upserts[0].Type, Is.EqualTo(MessageEventType.Notify));
            var stub = f.Upserts[0].Messages.Single();
            Assert.That(stub.Key.RemoteJid, Is.EqualTo(CommunityJid));
            Assert.That(stub.Key.FromMe, Is.False);
            Assert.That(stub.Key.Participant, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(stub.Key.Id, Does.StartWith("3EB0").And.Length.EqualTo(22));
            Assert.That(stub.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupParticipantAdd));
            Assert.That(stub.Participant, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(stub.MessageStubParameters.Single(), Does.Contain(MeId));
            Assert.That(stub.MessageTimestamp, Is.GreaterThan(0UL));
        }

        [Test]
        public async Task AcceptedInviteV4_WithOnlyTheSenderJid_DoesNotEmitAnUpdate()
        {
            using var f = new SocketFixture();
            var invite = new GroupInviteMessage { GroupJid = CommunityJid, InviteCode = "CODE", InviteExpiration = 1 };

            await f.Socket.ApplyAcceptedInviteV4(new MessageKey { RemoteJid = "27111@s.whatsapp.net" }, invite);

            Assert.That(f.Updates, Is.Empty);
            Assert.That(f.Upserts, Has.Count.EqualTo(1));
        }

        [Test]
        public void SerializeMe_OmitsEmptyFields()
        {
            Assert.That(CommunitiesSocket.SerializeMe(new ContactModel { ID = MeId, LID = "", Name = "Me" }), Is.EqualTo($"{{\"id\":\"{MeId}\",\"name\":\"Me\"}}"));
        }

        [Test]
        public void GenerateMessageIDV2_Is3EB0Plus18UpperHex()
        {
            var id = GenericUtils.GenerateMessageIDV2(MeId);
            Assert.That(id, Does.Match("^3EB0[0-9A-F]{18}$"));
            Assert.That(GenericUtils.GenerateMessageIDV2(), Is.Not.EqualTo(GenericUtils.GenerateMessageIDV2()));
        }

        // ================================================================ business: update profile

        [Test]
        public void UpdateBusinessProfile_SendsOnlyTheFieldsThatAreSet()
        {
            var iq = BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps { Address = "1 Main Rd", Description = "We sell things" });
            AssertIq(iq, "@s.whatsapp.net", "set", "w:biz");
            var profile = Child(iq, "business_profile");
            Assert.That(profile.attrs, Is.EquivalentTo(A(("v", "3"), ("mutation_type", "delta"))));
            Assert.That(Children(profile).Select(c => c.tag), Is.EqualTo(new[] { "address", "description" }));
            Assert.That(Child(profile, "address").content, Is.EqualTo("1 Main Rd"));
            Assert.That(Child(profile, "description").content, Is.EqualTo("We sell things"));
        }

        [Test]
        public void UpdateBusinessProfile_WebsitesBecomeOneNodeEach_AndAnEmptyListClearsNothing()
        {
            var profile = Child(BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps
            {
                Email = "a@b.co",
                Websites = ["https://a.example", "https://b.example"],
            }), "business_profile");

            Assert.That(Children(profile).Select(c => (c.tag, Str(c.content))),
                Is.EqualTo(new[] { ("email", "a@b.co"), ("website", "https://a.example"), ("website", "https://b.example") }));

            var empty = Child(BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps { Websites = [] }), "business_profile");
            Assert.That(Children(empty), Is.Empty);
        }

        [Test]
        public void UpdateBusinessProfile_Hours_SpecificHoursCarryOpenAndCloseTime()
        {
            var profile = Child(BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps
            {
                Hours = new BusinessHoursUpdate
                {
                    Timezone = "Africa/Johannesburg",
                    Days =
                    [
                        new HoursDay { Day = BusinessDayOfWeek.Mon, Mode = BusinessHoursMode.SpecificHours, OpenTimeInMinutes = "540", CloseTimeInMinutes = "1020" },
                        new HoursDay { Day = BusinessDayOfWeek.Sat, Mode = BusinessHoursMode.Open24h },
                        new HoursDay { Day = BusinessDayOfWeek.Sun, Mode = BusinessHoursMode.AppointmentOnly },
                    ],
                },
            }), "business_profile");

            var hours = Child(profile, "business_hours");
            Assert.That(hours.attrs, Is.EquivalentTo(A(("timezone", "Africa/Johannesburg"))));
            var days = Children(hours);
            Assert.That(days.Select(d => d.tag).Distinct(), Is.EqualTo(new[] { "business_hours_config" }));
            Assert.That(days[0].attrs, Is.EquivalentTo(A(("day_of_week", "mon"), ("mode", "specific_hours"), ("open_time", "540"), ("close_time", "1020"))));
            Assert.That(days[1].attrs, Is.EquivalentTo(A(("day_of_week", "sat"), ("mode", "open_24h"))));
            Assert.That(days[2].attrs, Is.EquivalentTo(A(("day_of_week", "sun"), ("mode", "appointment_only"))));
        }

        [Test]
        public void CoverPhoto_UpdateAndRemoveNodes()
        {
            var update = BusinessSocket.BuildUpdateCoverPhotoNode(123456789012345, "HMAC", 1700000000);
            AssertIq(update, "@s.whatsapp.net", "set", "w:biz");
            var profile = Child(update, "business_profile");
            Assert.That(profile.attrs, Is.EquivalentTo(A(("v", "3"), ("mutation_type", "delta"))));
            Assert.That(Child(profile, "cover_photo").attrs, Is.EquivalentTo(A(("id", "123456789012345"), ("op", "update"), ("token", "HMAC"), ("ts", "1700000000"))));

            var remove = BusinessSocket.BuildRemoveCoverPhotoNode("123456789012345");
            AssertIq(remove, "@s.whatsapp.net", "set", "w:biz");
            Assert.That(Child(Child(remove, "business_profile"), "cover_photo").attrs, Is.EquivalentTo(A(("op", "delete"), ("id", "123456789012345"))));
        }

        [Test]
        public void MediaUploadResult_ParsesTheCoverPhotoFields_AndTheUploadPathExists()
        {
            var result = System.Text.Json.JsonSerializer.Deserialize<MediaUploadResult>(
                "{\"url\":\"https://x\",\"direct_path\":\"/pps/biz-cover-photo/abc\",\"meta_hmac\":\"HMAC\",\"fbid\":123456789012345,\"ts\":1700000000}")!;
            Assert.That(result.MetaHmac, Is.EqualTo("HMAC"));
            Assert.That(result.Fbid, Is.EqualTo(123456789012345L));
            Assert.That(result.Ts, Is.EqualTo(1700000000L));
            Assert.That(MediaMessageUtil.MEDIA_PATH_MAP["biz-cover-photo"], Is.EqualTo("/pps/biz-cover-photo"));
            Assert.That(MediaMessageUtil.MEDIA_PATH_MAP["product-catalog-image"], Is.EqualTo("/product/image"));
        }

        // ================================================================ business: profile fetch

        [Test]
        public void GetBusinessProfile_NodeShape()
        {
            var iq = ChatSocket.BuildGetBusinessProfileNode("27111@s.whatsapp.net");
            Assert.That(iq.attrs, Is.EquivalentTo(A(("to", "s.whatsapp.net"), ("xmlns", "w:biz"), ("type", "get"))));
            var profile = Child(iq, "business_profile");
            Assert.That(profile.attrs, Is.EquivalentTo(A(("v", "244"))));
            Assert.That(Child(profile, "profile").attrs, Is.EquivalentTo(A(("jid", "27111@s.whatsapp.net"))));
        }

        [Test]
        public void ParseBusinessProfile_ReadsAllFields()
        {
            var result = Kids("iq", A(("type", "result")), Kids("business_profile", A(("v", "244")), Kids("profile", A(("jid", "27111@s.whatsapp.net")),
                Text("address", "1 Main Rd"),
                Text("description", "We sell things"),
                Text("website", "https://shop.example"),
                Text("email", "shop@example.com"),
                Kids("categories", null, Text("category", "Retail")),
                Kids("business_hours", A(("timezone", "Africa/Johannesburg")),
                    N("business_hours_config", A(("day_of_week", "mon"), ("mode", "specific_hours"), ("open_time", "540"), ("close_time", "1020"))),
                    N("business_hours_config", A(("day_of_week", "sun"), ("mode", "appointment_only")))))));
            var profile = BusinessUtils.ParseBusinessProfile(result)!;

            Assert.That(profile.Wid, Is.EqualTo("27111@s.whatsapp.net"));
            Assert.That(profile.Address, Is.EqualTo("1 Main Rd"));
            Assert.That(profile.Description, Is.EqualTo("We sell things"));
            Assert.That(profile.Website, Is.EqualTo(new[] { "https://shop.example" }));
            Assert.That(profile.Email, Is.EqualTo("shop@example.com"));
            Assert.That(profile.Category, Is.EqualTo("Retail"));
            Assert.That(profile.BusinessHours.Timezone, Is.EqualTo("Africa/Johannesburg"));
            var config = profile.BusinessHours.BusinessConfig!;
            Assert.That(config, Has.Count.EqualTo(2));
            Assert.That((config[0].DayOfWeek, config[0].Mode, config[0].OpenTime, config[0].CloseTime), Is.EqualTo(("mon", "specific_hours", (int?)540, (int?)1020)));
            Assert.That((config[1].DayOfWeek, config[1].Mode, config[1].OpenTime), Is.EqualTo(("sun", "appointment_only", (int?)null)));
        }

        [Test]
        public void ParseBusinessProfile_Minimal_DefaultsDescriptionAndWebsite()
        {
            var result = Kids("iq", null, Kids("business_profile", null, Kids("profile", A(("jid", "27111@s.whatsapp.net")))));
            var profile = BusinessUtils.ParseBusinessProfile(result)!;
            Assert.That(profile.Description, Is.EqualTo(""));
            Assert.That(profile.Website, Is.Empty);
            Assert.That(profile.Email, Is.Null);
            Assert.That(profile.BusinessHours.BusinessConfig, Is.Null);
        }

        [Test]
        public void ParseBusinessProfile_WithoutAProfile_IsNull()
        {
            Assert.That(BusinessUtils.ParseBusinessProfile(Kids("iq", null, N("business_profile"))), Is.Null);
            Assert.That(BusinessUtils.ParseBusinessProfile(Kids("iq", null)), Is.Null);
        }

        // ================================================================ business: catalog / collections / orders

        [Test]
        public void GetCatalog_NodeShape_DefaultLimitAndCursor()
        {
            var iq = BusinessSocket.BuildGetCatalogNode("27111@s.whatsapp.net", null, null);
            AssertIq(iq, "@s.whatsapp.net", "get", "w:biz:catalog");
            var catalog = Child(iq, "product_catalog");
            Assert.That(catalog.attrs, Is.EquivalentTo(A(("jid", "27111@s.whatsapp.net"), ("allow_shop_source", "true"))));
            Assert.That(Children(catalog).Select(c => (c.tag, Str(c.content))), Is.EqualTo(new[] { ("limit", "10"), ("width", "100"), ("height", "100") }));
            Assert.That(Children(catalog).All(c => c.content is byte[]), Is.True, "limit/width/height are buffers");
        }

        [Test]
        public void GetCatalog_NodeShape_WithLimitAndCursor()
        {
            var catalog = Child(BusinessSocket.BuildGetCatalogNode("27111@s.whatsapp.net", 25, "CURSOR"), "product_catalog");
            Assert.That(Children(catalog).Select(c => (c.tag, Str(c.content))), Is.EqualTo(new[] { ("limit", "25"), ("width", "100"), ("height", "100"), ("after", "CURSOR") }));
            Assert.That(Child(catalog, "after").content, Is.TypeOf<string>(), "the cursor is a string, like Baileys");
        }

        [Test]
        public void GetCollections_NodeShape()
        {
            var iq = BusinessSocket.BuildGetCollectionsNode("27111@s.whatsapp.net", 51);
            Assert.That(iq.attrs, Is.EquivalentTo(A(("to", "@s.whatsapp.net"), ("type", "get"), ("xmlns", "w:biz:catalog"), ("smax_id", "35"))));
            var collections = Child(iq, "collections");
            Assert.That(collections.attrs, Is.EquivalentTo(A(("biz_jid", "27111@s.whatsapp.net"))));
            Assert.That(Children(collections).Select(c => (c.tag, Str(c.content))),
                Is.EqualTo(new[] { ("collection_limit", "51"), ("item_limit", "51"), ("width", "100"), ("height", "100") }));
        }

        [Test]
        public void GetOrderDetails_NodeShape()
        {
            var iq = BusinessSocket.BuildGetOrderDetailsNode("ORDER1", "TOKENB64");
            Assert.That(iq.attrs, Is.EquivalentTo(A(("to", "@s.whatsapp.net"), ("type", "get"), ("xmlns", "fb:thrift_iq"), ("smax_id", "5"))));
            var order = Child(iq, "order");
            Assert.That(order.attrs, Is.EquivalentTo(A(("op", "get"), ("id", "ORDER1"))));
            var dims = Child(order, "image_dimensions");
            Assert.That(Children(dims).Select(c => (c.tag, Str(c.content))), Is.EqualTo(new[] { ("width", "100"), ("height", "100") }));
            Assert.That(Str(Child(order, "token").content), Is.EqualTo("TOKENB64"));
            Assert.That(Child(order, "token").content, Is.TypeOf<byte[]>());
        }

        private static BinaryNode ProductNode(string id, string name, bool hidden = false) => Kids("product", hidden ? A(("is_hidden", "true")) : null,
            Text("id", id),
            Kids("media", null, Kids("image", null, Text("request_image_url", "https://mmg.whatsapp.net/req"), Text("original_image_url", "https://mmg.whatsapp.net/orig"))),
            Kids("status_info", null, Text("status", "APPROVED")),
            Text("name", name),
            Text("retailer_id", "SKU-1"),
            Text("url", "https://shop.example/p"),
            Text("description", "A fine thing"),
            Text("price", "15000"),
            Text("currency", "ZAR"));

        [Test]
        public void ParseCatalogNode_ReadsProductsAndPaging()
        {
            var result = Kids("iq", null, Kids("product_catalog", null,
                ProductNode("P1", "Widget"), ProductNode("P2", "Gadget", hidden: true),
                Kids("paging", null, Text("after", "NEXTCURSOR"))));
            var catalog = BusinessUtils.ParseCatalogNode(result);

            Assert.That(catalog.NextPageCursor, Is.EqualTo("NEXTCURSOR"));
            Assert.That(catalog.Products.Select(p => p.Id), Is.EqualTo(new[] { "P1", "P2" }));
            var p1 = catalog.Products[0];
            Assert.That(p1.Name, Is.EqualTo("Widget"));
            Assert.That(p1.Description, Is.EqualTo("A fine thing"));
            Assert.That(p1.RetailerId, Is.EqualTo("SKU-1"));
            Assert.That(p1.Url, Is.EqualTo("https://shop.example/p"));
            Assert.That(p1.Price, Is.EqualTo(15000m));
            Assert.That(p1.Currency, Is.EqualTo("ZAR"));
            Assert.That(p1.IsHidden, Is.False);
            Assert.That(p1.Availability, Is.EqualTo("in stock"));
            Assert.That(p1.ImageUrls["requested"], Is.EqualTo("https://mmg.whatsapp.net/req"));
            Assert.That(p1.ImageUrls["original"], Is.EqualTo("https://mmg.whatsapp.net/orig"));
            Assert.That(p1.ReviewStatus["whatsapp"], Is.EqualTo("APPROVED"));
            Assert.That(catalog.Products[1].IsHidden, Is.True);
        }

        [Test]
        public void ParseCatalogNode_WithoutPaging_HasNoCursor_AndAnEmptyCatalogHasNoProducts()
        {
            Assert.That(BusinessUtils.ParseCatalogNode(Kids("iq", null, Kids("product_catalog", null, ProductNode("P1", "W")))).NextPageCursor, Is.Null);
            var empty = BusinessUtils.ParseCatalogNode(Kids("iq", null));
            Assert.That(empty.Products, Is.Empty);
            Assert.That(empty.NextPageCursor, Is.Null);
        }

        [Test]
        public void ParseProductNode_ToleratesMissingChildren()
        {
            var product = BusinessUtils.ParseProductNode(Kids("product", null, Text("id", "P9")));
            Assert.That(product.Id, Is.EqualTo("P9"));
            Assert.That(product.Name, Is.Null);
            Assert.That(product.ImageUrls["requested"], Is.Null);
            Assert.That(product.ReviewStatus["whatsapp"], Is.Null);
            Assert.That(product.Price, Is.EqualTo(0m));
        }

        [Test]
        public void ParseCollectionsNode_ReadsCollectionsWithStatus()
        {
            var result = Kids("iq", null, Kids("collections", null,
                Kids("collection", null, Text("id", "C1"), Text("name", "Summer"), ProductNode("P1", "Widget"),
                    Kids("status_info", null, Text("status", "APPROVED"), Text("can_appeal", "false"))),
                Kids("collection", null, Text("id", "C2"), Text("name", "Winter"),
                    Kids("status_info", null, Text("status", "REJECTED"), Text("can_appeal", "true")))));
            var collections = BusinessUtils.ParseCollectionsNode(result).Collections;

            Assert.That(collections.Select(c => (c.Id, c.Name)), Is.EqualTo(new[] { ("C1", "Summer"), ("C2", "Winter") }));
            Assert.That(collections[0].Products.Select(p => p.Id), Is.EqualTo(new[] { "P1" }));
            Assert.That((collections[0].Status.Status, collections[0].Status.CanAppeal), Is.EqualTo(("APPROVED", false)));
            Assert.That((collections[1].Status.Status, collections[1].Status.CanAppeal), Is.EqualTo(("REJECTED", true)));
            Assert.That(collections[1].Products, Is.Empty);
            Assert.That(BusinessUtils.ParseCollectionsNode(Kids("iq", null)).Collections, Is.Empty);
        }

        [Test]
        public void ParseOrderDetailsNode_ReadsPriceAndProducts()
        {
            var result = Kids("iq", null, Kids("order", null,
                Kids("product", null, Text("id", "P1"), Text("name", "Widget"), Kids("image", null, Text("url", "https://mmg.whatsapp.net/i")),
                    Text("price", "15000"), Text("currency", "ZAR"), Text("quantity", "2")),
                Kids("price", null, Text("total", "30000"), Text("currency", "ZAR"))));
            var order = BusinessUtils.ParseOrderDetailsNode(result);

            Assert.That(order.Price.Total, Is.EqualTo(30000m));
            Assert.That(order.Price.Currency, Is.EqualTo("ZAR"));
            var product = order.Products.Single();
            Assert.That((product.Id, product.Name, product.ImageUrl, product.Price, product.Currency, product.Quantity),
                Is.EqualTo(("P1", "Widget", "https://mmg.whatsapp.net/i", 15000m, "ZAR", 2m)));
        }

        // ================================================================ business: products

        private static ProductCreate NewProduct() => new()
        {
            Name = "Widget",
            Description = "A fine thing",
            RetailerId = "SKU-1",
            Price = 15000m,
            Currency = "ZAR",
            OriginCountryCode = "ZA",
            Images = [ProductImage.FromUrl("https://mmg.whatsapp.net/v/t/img1"), ProductImage.FromUrl("https://mmg.whatsapp.net/v/t/img2")],
        };

        [Test]
        public void ToProductNode_Create_HasEveryFieldInBaileysOrder()
        {
            var create = NewProduct();
            create.IsHidden = false;
            var node = BusinessUtils.ToProductNode(null, create);

            Assert.That(node.tag, Is.EqualTo("product"));
            Assert.That(node.attrs, Is.EquivalentTo(A(("is_hidden", "false"))));
            Assert.That(Children(node).Select(c => c.tag), Is.EqualTo(new[] { "name", "description", "retailer_id", "media", "price", "currency", "compliance_info" }));
            Assert.That(Children(node).Where(c => c.content is byte[]).Select(c => c.tag), Is.EqualTo(new[] { "name", "description", "retailer_id", "price", "currency" }));
            Assert.That(Str(Child(node, "name").content), Is.EqualTo("Widget"));
            Assert.That(Str(Child(node, "price").content), Is.EqualTo("15000"));
            var images = Children(Child(node, "media"));
            Assert.That(images.Select(i => i.tag).Distinct(), Is.EqualTo(new[] { "image" }));
            Assert.That(images.Select(i => Str(Child(i, "url").content)), Is.EqualTo(new[] { "https://mmg.whatsapp.net/v/t/img1", "https://mmg.whatsapp.net/v/t/img2" }));
            Assert.That(Str(Child(Child(node, "compliance_info"), "country_code_origin").content), Is.EqualTo("ZA"));
        }

        [Test]
        public void ToProductNode_Update_HasTheIdFirst_NoComplianceAndOnlyTheSetFields()
        {
            var node = BusinessUtils.ToProductNode("P1", new ProductUpdate { Name = "New", IsHidden = true });
            Assert.That(node.attrs, Is.EquivalentTo(A(("is_hidden", "true"))));
            Assert.That(Children(node).Select(c => c.tag), Is.EqualTo(new[] { "id", "name" }));
            Assert.That(Str(Child(node, "id").content), Is.EqualTo("P1"));
        }

        [Test]
        public void ToProductNode_CreateWithoutOriginCountry_IsCountryOriginExempt()
        {
            var create = NewProduct();
            create.OriginCountryCode = null;
            var node = BusinessUtils.ToProductNode(null, create);
            Assert.That(node.attrs, Is.EquivalentTo(A(("compliance_category", "COUNTRY_ORIGIN_EXEMPT"))));
            Assert.That(Children(node).Select(c => c.tag), Does.Not.Contain("compliance_info"));
        }

        [Test]
        public void ToProductNode_NonIntegerPrice_UsesTheInvariantShortestForm()
        {
            var node = BusinessUtils.ToProductNode(null, new ProductCreate { Price = 12.50m });
            Assert.That(Str(Child(node, "price").content), Is.EqualTo("12.5"));
            Assert.That(BusinessUtils.FormatNumber(1000.00m), Is.EqualTo("1000"));
        }

        [Test]
        public void ToProductNode_AnImageThatIsNotUploaded_IsABadRequest()
        {
            var create = NewProduct();
            create.Images = [ProductImage.FromBytes([1, 2, 3])];
            var ex = Assert.Throws<Boom>(() => BusinessUtils.ToProductNode(null, create))!;
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        [Test]
        public void ProductEditNodes_CreateUpdateAndDelete()
        {
            var productNode = BusinessUtils.ToProductNode("P1", new ProductUpdate { Name = "N" });

            var edit = BusinessSocket.BuildProductEditNode("product_catalog_edit", productNode);
            AssertIq(edit, "@s.whatsapp.net", "set", "w:biz:catalog");
            var editNode = Child(edit, "product_catalog_edit");
            Assert.That(editNode.attrs, Is.EquivalentTo(A(("v", "1"))));
            Assert.That(Children(editNode).Select(c => c.tag), Is.EqualTo(new[] { "product", "width", "height" }));
            Assert.That(Child(editNode, "width").content, Is.EqualTo("100"), "width/height are strings here, like Baileys");

            var add = BusinessSocket.BuildProductEditNode("product_catalog_add", productNode);
            Assert.That(Child(add, "product_catalog_add").attrs, Is.EquivalentTo(A(("v", "1"))));

            var delete = BusinessSocket.BuildProductDeleteNode(["P1", "P2"]);
            AssertIq(delete, "@s.whatsapp.net", "set", "w:biz:catalog");
            var del = Child(delete, "product_catalog_delete");
            Assert.That(del.attrs, Is.EquivalentTo(A(("v", "1"))));
            Assert.That(Children(del).Select(p => Str(Child(p, "id").content)), Is.EqualTo(new[] { "P1", "P2" }));
            Assert.That(Child(Children(del)[0], "id").content, Is.TypeOf<byte[]>());
        }

        // ---------------------------------------------------------------- product image upload

        [Test]
        public async Task UploadingNecessaryImages_KeepsWhatsAppUrls_AndUploadsTheRest_InOrder()
        {
            var uploads = new List<(byte[] Data, MediaUploadOptions Options)>();
            BusinessUtils.UploadToServer upload = (stream, options) =>
            {
                lock (uploads)
                {
                    uploads.Add((stream.ToArray(), options));
                    return Task.FromResult<MediaUploadResult?>(new MediaUploadResult { DirectPath = "/v/t/up" + stream.ToArray()[0] });
                }
            };

            var bytes = new byte[] { 1, 2, 3, 4 };
            var images = await BusinessUtils.UploadingNecessaryImages(
                [ProductImage.FromBytes(bytes), ProductImage.FromUrl("https://mmg.whatsapp.net/already"), ProductImage.FromStream(new MemoryStream([9, 9]))], upload);

            Assert.That(images.Select(i => i.Url), Is.EqualTo(new[]
            {
                "https://mmg.whatsapp.net/v/t/up1", "https://mmg.whatsapp.net/already", "https://mmg.whatsapp.net/v/t/up9",
            }));
            Assert.That(uploads, Has.Count.EqualTo(2));
            var first = uploads.Single(u => u.Data[0] == 1);
            Assert.That(first.Data, Is.EqualTo(bytes));
            Assert.That(first.Options.MediaType, Is.EqualTo("product-catalog-image"));
            Assert.That(first.Options.FileEncSha256B64, Is.EqualTo(Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(bytes))));
            Assert.That(first.Options.TimeOutMs, Is.EqualTo(30_000UL));
        }

        [Test]
        public void UploadingNecessaryImages_AFailedUpload_IsABoom()
        {
            BusinessUtils.UploadToServer upload = (_, _) => Task.FromResult<MediaUploadResult?>(null);
            Assert.ThrowsAsync<Boom>(() => BusinessUtils.UploadingNecessaryImages([ProductImage.FromBytes([1])], upload));
        }

        [Test]
        public async Task UploadingNecessaryImagesOfProduct_ReturnsACopyWithUploadedImages_AndKeepsTheCreateType()
        {
            BusinessUtils.UploadToServer upload = (_, _) => Task.FromResult<MediaUploadResult?>(new MediaUploadResult { DirectPath = "/v/t/new" });
            var create = NewProduct();
            create.Images = [ProductImage.FromBytes([1, 2])];
            create.IsHidden = true;

            var result = await BusinessUtils.UploadingNecessaryImagesOfProduct(create, upload);

            Assert.That(result, Is.Not.SameAs(create));
            Assert.That(result.OriginCountryCode, Is.EqualTo("ZA"));
            Assert.That(result.Name, Is.EqualTo("Widget"));
            Assert.That(result.IsHidden, Is.True);
            Assert.That(result.Images!.Single().Url, Is.EqualTo("https://mmg.whatsapp.net/v/t/new"));
            Assert.That(create.Images.Single().Data, Is.Not.Null, "the caller's product keeps its images");
        }

        [Test]
        public async Task UploadingNecessaryImagesOfProduct_WithoutImages_KeepsThemUndefined()
        {
            BusinessUtils.UploadToServer upload = (_, _) => throw new InvalidOperationException("must not upload");
            var result = await BusinessUtils.UploadingNecessaryImagesOfProduct(new ProductUpdate { Name = "x" }, upload);
            Assert.That(result.Images, Is.Null);
            Assert.That(BusinessUtils.ToProductNode("P1", result).tag, Is.EqualTo("product"));
        }

        [Test]
        public void GetUrlFromDirectPath_UsesTheDefaultMediaHost()
        {
            Assert.That(MediaMessageUtil.GetUrlFromDirectPath("/v/t/x"), Is.EqualTo("https://mmg.whatsapp.net/v/t/x"));
            Assert.That(MediaMessageUtil.GetUrlFromDirectPath("/v/t/x", "other.example"), Is.EqualTo("https://other.example/v/t/x"));
        }
    }
}
