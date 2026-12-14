using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;
using System.Text;

namespace BaileysCSharp.Core.Socket
{

    public abstract class GroupSocket : ChatSocket
    {
        public GroupSocket([NotNull] SocketConfig config) : base(config)
        {

        }


        protected override async Task<bool> HandleDirtyUpdate(BinaryNode node)
        {
            var dirtyNode = GetBinaryNodeChild(node, "dirty");
            if (dirtyNode?.getattr("type") == "groups")
            {
                await GroupFetchAllParticipating();
                await CleanDirtyBits("groups");
                return true;
            }
            else
            {
                return await base.HandleDirtyUpdate(node);
            }
        }

        /// <summary>Baileys <c>groupFetchAllParticipating</c> request.</summary>
        internal static BinaryNode BuildGroupFetchAllParticipatingNode() => new()
        {
            tag = "iq",
            attrs = { ["to"] = "@g.us", ["xmlns"] = "w:g2", ["type"] = "get" },
            content = new[]
            {
                new BinaryNode
                {
                    tag = "participating",
                    content = new[] { new BinaryNode { tag = "participants" }, new BinaryNode { tag = "description" } },
                },
            },
        };

        /// <summary>Baileys <c>groupFetchAllParticipating</c> parsing: every <c>group</c> of the <c>groups</c> child, keyed by id.</summary>
        internal static Dictionary<string, GroupMetadataModel> ParseAllParticipatingGroups(BinaryNode result)
        {
            var data = new Dictionary<string, GroupMetadataModel>();
            var groupsChild = GetBinaryNodeChild(result, "groups");
            if (groupsChild != null)
            {
                foreach (var groupNode in GetBinaryNodeChildren(groupsChild, "group"))
                {
                    var meta = GroupUtils.ExtractGroupMetadata(new BinaryNode { tag = "result", content = new[] { groupNode } });
                    data[meta.ID] = meta;
                }
            }
            return data;
        }

        /// <summary>Baileys <c>groupFetchAllParticipating</c>: emits <c>groups.update</c> with all groups and returns them keyed by id.</summary>
        public async Task<Dictionary<string, GroupMetadataModel>> GroupFetchAllParticipating()
        {
            var result = await Query(BuildGroupFetchAllParticipatingNode());
            var data = ParseAllParticipatingGroups(result);
            EV.Emit(BaileysEvents.GroupsUpdate, (IReadOnlyList<GroupMetadataModel>)data.Values.ToList());
            return data;
        }


        public async Task<BinaryNode> GroupQuery(string jid, string type, BinaryNode[] content)
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs = {
                    { "type",type},
                    {"xmlns","w:g2" },
                    {"to",jid},
                },
                content = content
            };

            return await Query(node);
        }

        public async Task<GroupMetadataModel> GroupMetaData(string jid)
        {
            var result = await GroupQuery(jid, "get", [new BinaryNode()
            {
                tag = "query",
                attrs = {
                    {"request","interactive" }
                }
            }]);

            return ExtractGroupMetaData(result);
        }

        //groupCreate
        public async Task<GroupMetadataModel> GroupCreate(string subject, string[] participants, GroupCreateOptions? options = null)
        {
            var key = GenerateMessageID();
            var result = await GroupQuery("@g.us", "set", [BuildGroupCreateNode(subject, key, participants, options)]);

            var metaData = ExtractGroupMetaData(result);
            return metaData;
        }

        /// <summary>Baileys <c>groupCreate</c> child: the participants and, when asked for, <c>&lt;member_share_group_history_mode&gt;</c>.</summary>
        internal static BinaryNode BuildGroupCreateNode(string subject, string key, IEnumerable<string> participants, GroupCreateOptions? options = null)
        {
            var content = participants.Select(x => new BinaryNode()
            {
                tag = "participant",
                attrs = { { "jid", x } }
            }).ToList();
            if (options?.MemberShareGroupHistoryMode is { } mode)
            {
                content.Add(new BinaryNode() { tag = "member_share_group_history_mode", content = ShareHistoryModeWire(mode) });
            }

            return new BinaryNode()
            {
                tag = "create",
                attrs = {
                    {"subject",subject },
                    {"key",key }
                },
                content = content.ToArray()
            };
        }

        internal static string ShareHistoryModeWire(MemberShareHistoryMode mode)
            => mode == MemberShareHistoryMode.AllMemberShare ? GroupMemberShareHistoryModes.AllMemberShare : GroupMemberShareHistoryModes.AdminShare;

        /// <summary>
        /// Baileys <c>groupMemberShareHistoryMode</c>: sets who may send the recent message history to new members. WA Web changes this with the MEX
        /// mutation <c>WAWebMexUpdateGroupPropertyJobMutation</c>; any state other than <c>ACTIVE</c> in the answer is a failure (Boom 405).
        /// </summary>
        public async Task GroupMemberShareHistoryMode(string jid, MemberShareHistoryMode mode)
        {
            var result = await ExecuteWMexQuery<System.Text.Json.JsonElement?>(
                new Dictionary<string, object?>
                {
                    ["group_id"] = jid,
                    ["update"] = new Dictionary<string, object?> { ["member_share_group_history_mode"] = mode == MemberShareHistoryMode.AllMemberShare ? "ALL_MEMBER_SHARE" : "ADMIN_SHARE" },
                },
                QueryIds.GROUP_UPDATE_PROPERTY,
                XWAPaths.xwa2_group_update_property).ConfigureAwait(false);
            if (result is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
                && payload.TryGetProperty("state", out var state)
                && state.ValueKind == System.Text.Json.JsonValueKind.String
                && state.GetString() is { Length: > 0 } stateName
                && stateName != "ACTIVE")
            {
                throw new Boom($"group property update failed, group is in {stateName} state", new BoomData(405) { Payload = payload.Clone() });
            }
        }

        //groupLeave
        public async Task GroupLeave(string id)
        {
            var result = await GroupQuery("@g.us", "set", [new BinaryNode()
            {
                tag = "leave",
                attrs = {
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag ="group",
                        attrs = {
                            {"id", id }
                        }
                    }
                }
            }]);
        }
        //groupUpdateSubject
        public async Task GroupUpdateSubject(string jid, string subject)
        {
            var result = await GroupQuery(jid, "set", [new BinaryNode()
            {
                tag = "subject",
                content = Encoding.UTF8.GetBytes(subject)
            }]);
        }

        //groupRequestParticipantsList
        public async Task<GroupMetadataModel> GroupRequestParticipantsList(string jid)
        {
            var result = await GroupQuery(jid, "set", [new BinaryNode()
            {
                tag = "membership_approval_requests",
                attrs = { }
            }]);

            var node = GetBinaryNodeChild(result, "membership_approval_requests");
            var participant = GetBinaryNodeChild(node, "membership_approval_request");

            //This needs to be tested

            return ExtractGroupMetaData(result);
        }
        //groupRequestParticipantsUpdate
        public async Task GroupRequestParticipantsUpdate(string jid, string[] participants, string action)
        {
            var result = await GroupQuery(jid, "set", [new BinaryNode()
            {
                tag = "membership_requests_action",
                content = new BinaryNode[]{
                    new BinaryNode(){
                        tag = action,
                        content = participants.Select(x =>
                            new BinaryNode()
                            {
                                tag = "participant",
                                attrs = {
                                    {"jid",x }
                                }
                            }
                        ).ToArray()
                    }
                }
            }]);

            var node = GetBinaryNodeChild(result, "membership_requests_action");
            var nodeAction = GetBinaryNodeChild(node, action);
            var participantsAffected = GetBinaryNodeChildren(nodeAction, "participant");

            //return participantsAffected.map(p => {
            //    return { status: p.attrs.error || '200', jid: p.attrs.jid }
            //})
        }
        //groupParticipantsUpdate


        public async Task<List<GroupParticipantResult>> GroupParticipantsUpdate(string jid, string[] participants, ParticipantAction action)
        {
            var result = await GroupQuery(jid, "set", [new BinaryNode()
            {
                tag = action.ToString().ToLower(),
                attrs = {},
                content =  participants.Select(x =>
                            new BinaryNode()
                            {
                                tag = "participant",
                                attrs = {
                                    {"jid",x }
                                }
                            }
                        ).ToArray()
            }]);

            return ParseGroupParticipantsUpdate(result, action);
        }

        /// <summary>
        /// The result of <see cref="GroupParticipantsUpdate"/>. In LID groups <c>jid</c> is the participant's LID; the PN comes in
        /// <c>phone_number</c> on every add/remove/promote/demote result.
        /// </summary>
        internal static List<GroupParticipantResult> ParseGroupParticipantsUpdate(BinaryNode result, ParticipantAction action)
        {
            var node = GetBinaryNodeChild(result, action.ToString().ToLower());
            return GetBinaryNodeChildren(node, "participant").Select(p => new GroupParticipantResult
            {
                Status = !string.IsNullOrEmpty(p.getattr("error")) ? p.getattr("error")! : "200",
                Jid = p.getattr("jid"),
                PhoneNumber = !string.IsNullOrEmpty(p.getattr("phone_number")) ? p.getattr("phone_number") : null,
                Content = p,
            }).ToList();
        }
        //groupUpdateDescription
        public async Task GroupUpdateDescription(string jid, string description)
        {
            var metadata = await GroupMetaData(jid);
            var node = BuildGroupUpdateDescriptionNode(description, metadata?.DescID, GenerateMessageID());

            var result = await GroupQuery(jid, "set", [node]);
        }

        //groupInviteCode
        public async Task<string> GroupInviteCode(string jid)
        {
            var result = await GroupQuery(jid, "get", [new BinaryNode() { tag = "invite", }]);
            var inviteNode = GetBinaryNodeChild(result, "invite");
            return inviteNode?.getattr("code") ?? "";
        }
        //groupRevokeInvite
        public async Task<string> GroupRevokeInvite(string jid)
        {
            var result = await GroupQuery(jid, "set", [new BinaryNode() { tag = "invite", }]);
            var inviteNode = GetBinaryNodeChild(result, "invite");
            return inviteNode?.getattr("code") ?? "";
        }
        //groupAcceptInvite
        public async Task<string> GroupAcceptInvite(string code)
        {
            var result = await GroupQuery("@g.us", "set", [new BinaryNode() { tag = "invite", attrs = { { "code", code } } }]);
            var inviteNode = GetBinaryNodeChild(result, "invite");
            return inviteNode?.getattr("code") ?? "";
        }
        //groupAcceptInviteV4
        //groupGetInviteInfo
        public async Task<GroupMetadataModel> GroupGetInviteInfo(string code)
        {
            var result = await GroupQuery("@g.us", "get", [new BinaryNode() { tag = "invite", attrs = { { "code", code } } }]);
            return ExtractGroupMetaData(result);
        }
        //groupToggleEphemeral
        public async Task GroupToggleEphemeral(string jid, ulong ephemeralExpiration = 0)
        {
            BinaryNode node;
            if (ephemeralExpiration > 0)
            {
                node = new BinaryNode()
                {
                    tag = "ephemeral",
                    attrs = { { "expiration", ephemeralExpiration.ToString() } }
                };
            }
            else
            {
                node = new BinaryNode()
                {
                    tag = "not_ephemeral",
                };
            }
            var result = await GroupQuery(jid, "set", [node]);
        }
        //groupSettingUpdate
        public async Task GroupSettingUpdate(string jid, GroupSetting setting)
        {
            await GroupQuery(jid, "set", [new BinaryNode() { tag = setting.ToString().ToLower() }]);
        }
        //groupMemberAddMode
        public async Task GroupMemberAddMode(string jid, MemberAddMode mode)
        {
            await GroupQuery(jid, "set", [BuildGroupMemberAddModeNode(mode)]);
        }

        /// <summary>Baileys <c>groupMemberAddMode</c> child: the wire value is <c>admin_add</c> or <c>all_member_add</c>.</summary>
        internal static BinaryNode BuildGroupMemberAddModeNode(MemberAddMode mode) => new()
        {
            tag = "member_add_mode",
            content = Encoding.UTF8.GetBytes(mode == MemberAddMode.Admin_Add ? "admin_add" : "all_member_add")
        };

        /// <summary>Baileys <c>groupUpdateDescription</c> child: <c>prev</c> is the metadata description id.</summary>
        internal static BinaryNode BuildGroupUpdateDescriptionNode(string description, string? prev, string newId)
        {
            var attrs = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(description)) attrs["delete"] = "true"; else attrs["id"] = newId;
            if (!string.IsNullOrWhiteSpace(prev)) attrs["prev"] = prev;
            var node = new BinaryNode { tag = "description", attrs = attrs };
            if (!string.IsNullOrWhiteSpace(description))
                node.content = new[] { new BinaryNode { tag = "body", content = Encoding.UTF8.GetBytes(description) } };
            return node;
        }

        //groupJoinApprovalMode
        public async Task GroupJoinApprovalMode(string jid, MembershipApprovalMode mode)
        {
            await GroupQuery(jid, "set", [new BinaryNode()
            {
                tag = "membership_approval_mode",
                content = new BinaryNode[]{
                    new BinaryNode()
                    {
                        tag = "group_join",
                        attrs = {{"state",mode.ToString().ToLower()}}
                    }
                }
            }]);
        }



        /// <summary>Baileys <c>extractGroupMetadata</c> (see <see cref="GroupUtils.ExtractGroupMetadata"/>).</summary>
        public GroupMetadataModel ExtractGroupMetaData(BinaryNode result) => GroupUtils.ExtractGroupMetadata(result);
    }
}
