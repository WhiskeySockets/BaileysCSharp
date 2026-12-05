using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Proto;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Socket
{
    /// <summary>Baileys v7 <c>makeCommunitiesSocket</c> (communities.ts), the top of the socket chain (<c>WASocket</c> derives from it).</summary>
    public abstract class CommunitiesSocket : BusinessSocket
    {
        public CommunitiesSocket([NotNull] SocketConfig config) : base(config)
        {
        }

        // ---------------------------------------------------------------- dirty bits (communities.ts CB:ib,,dirty)

        /// <summary>Baileys <c>CB:ib,,dirty</c>: a <c>communities</c> dirty notification re-fetches all participating communities and cleans the <c>groups</c> dirty bits.</summary>
        protected override async Task<bool> HandleDirtyUpdate(BinaryNode node)
        {
            if (GetBinaryNodeChild(node, "dirty")?.getattr("type") == "communities")
            {
                await CommunityFetchAllParticipating().ConfigureAwait(false);
                await CleanDirtyBits("groups").ConfigureAwait(false);
                return true;
            }

            return await base.HandleDirtyUpdate(node).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- node builders (communities.ts)

        /// <summary>Baileys <c>communityQuery</c>: a <c>w:g2</c> iq to <paramref name="jid"/>.</summary>
        internal static BinaryNode BuildCommunityIq(string jid, string type, params BinaryNode[] content) => new()
        {
            tag = "iq",
            attrs = { ["type"] = type, ["xmlns"] = "w:g2", ["to"] = jid },
            content = content,
        };

        private static BinaryNode Participants(string tag, IEnumerable<string> jids, Dictionary<string, string>? attrs = null) => new()
        {
            tag = tag,
            attrs = attrs ?? new Dictionary<string, string>(),
            content = jids.Select(jid => new BinaryNode { tag = "participant", attrs = { ["jid"] = jid } }).ToArray(),
        };

        internal static BinaryNode BuildCommunityMetadataNode(string jid) =>
            BuildCommunityIq(jid, "get", new BinaryNode { tag = "query", attrs = { ["request"] = "interactive" } });

        /// <summary>Baileys <c>communityFetchAllParticipating</c> request.</summary>
        internal static BinaryNode BuildCommunityFetchAllParticipatingNode() => new()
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

        /// <summary>Baileys <c>communityCreate</c>: <paramref name="descriptionId"/> is <c>generateMessageID().substring(0, 12)</c>.</summary>
        internal static BinaryNode BuildCommunityCreateNode(string subject, string? body, string descriptionId) => BuildCommunityIq("@g.us", "set", new BinaryNode
        {
            tag = "create",
            attrs = { ["subject"] = subject },
            content = new[]
            {
                new BinaryNode
                {
                    tag = "description",
                    attrs = { ["id"] = descriptionId },
                    content = new[] { new BinaryNode { tag = "body", content = Encoding.UTF8.GetBytes(body ?? "") } },
                },
                new BinaryNode { tag = "parent", attrs = { ["default_membership_approval_mode"] = "request_required" } },
                new BinaryNode { tag = "allow_non_admin_sub_group_creation" },
                new BinaryNode { tag = "create_general_chat" },
            },
        });

        /// <summary>Baileys <c>communityCreateGroup</c>: <paramref name="key"/> is <c>generateMessageIDV2()</c>.</summary>
        internal static BinaryNode BuildCommunityCreateGroupNode(string subject, IEnumerable<string> participants, string parentCommunityJid, string key) => BuildCommunityIq("@g.us", "set", new BinaryNode
        {
            tag = "create",
            attrs = { ["subject"] = subject, ["key"] = key },
            content = participants
                .Select(jid => new BinaryNode { tag = "participant", attrs = { ["jid"] = jid } })
                .Append(new BinaryNode { tag = "linked_parent", attrs = { ["jid"] = parentCommunityJid } })
                .ToArray(),
        });

        internal static BinaryNode BuildCommunityLeaveNode(string id) => BuildCommunityIq("@g.us", "set", new BinaryNode
        {
            tag = "leave",
            content = new[] { new BinaryNode { tag = "community", attrs = { ["id"] = id } } },
        });

        internal static BinaryNode BuildCommunityUpdateSubjectNode(string jid, string subject) =>
            BuildCommunityIq(jid, "set", new BinaryNode { tag = "subject", content = Encoding.UTF8.GetBytes(subject) });

        internal static BinaryNode BuildCommunityLinkGroupNode(string groupJid, string parentCommunityJid) => BuildCommunityIq(parentCommunityJid, "set", new BinaryNode
        {
            tag = "links",
            content = new[]
            {
                new BinaryNode
                {
                    tag = "link",
                    attrs = { ["link_type"] = "sub_group" },
                    content = new[] { new BinaryNode { tag = "group", attrs = { ["jid"] = groupJid } } },
                },
            },
        });

        internal static BinaryNode BuildCommunityUnlinkGroupNode(string groupJid, string parentCommunityJid) => BuildCommunityIq(parentCommunityJid, "set", new BinaryNode
        {
            tag = "unlink",
            attrs = { ["unlink_type"] = "sub_group" },
            content = new[] { new BinaryNode { tag = "group", attrs = { ["jid"] = groupJid } } },
        });

        internal static BinaryNode BuildCommunityLinkedGroupsNode(string communityJid) =>
            BuildCommunityIq(communityJid, "get", new BinaryNode { tag = "sub_groups" });

        internal static BinaryNode BuildCommunityRequestParticipantsListNode(string jid) =>
            BuildCommunityIq(jid, "get", new BinaryNode { tag = "membership_approval_requests" });

        /// <summary>Baileys <c>communityRequestParticipantsUpdate</c>: <paramref name="action"/> is <c>approve</c> or <c>reject</c>.</summary>
        internal static BinaryNode BuildCommunityRequestParticipantsUpdateNode(string jid, IEnumerable<string> participants, string action) => BuildCommunityIq(jid, "set", new BinaryNode
        {
            tag = "membership_requests_action",
            content = new[] { Participants(action, participants) },
        });

        internal static string ParticipantActionWire(ParticipantAction action) => action.ToString().ToLowerInvariant();

        /// <summary>Baileys <c>communityParticipantsUpdate</c>: a <c>remove</c> also removes the participants from the linked groups.</summary>
        internal static BinaryNode BuildCommunityParticipantsUpdateNode(string jid, IEnumerable<string> participants, ParticipantAction action)
        {
            var tag = ParticipantActionWire(action);
            return BuildCommunityIq(jid, "set", Participants(tag, participants,
                action == ParticipantAction.Remove ? new Dictionary<string, string> { ["linked_groups"] = "true" } : null));
        }

        /// <summary>Baileys <c>communityUpdateDescription</c>: an empty description deletes it; <paramref name="prev"/> is the previous description id (null when none).</summary>
        internal static BinaryNode BuildCommunityUpdateDescriptionNode(string jid, string? description, string? prev, string newId)
        {
            var hasDescription = !string.IsNullOrEmpty(description);
            var node = new BinaryNode { tag = "description" };
            if (hasDescription) node.attrs["id"] = newId; else node.attrs["delete"] = "true";
            if (!string.IsNullOrEmpty(prev)) node.attrs["prev"] = prev;
            if (hasDescription)
            {
                node.content = new[] { new BinaryNode { tag = "body", content = Encoding.UTF8.GetBytes(description!) } };
            }
            return BuildCommunityIq(jid, "set", node);
        }

        internal static BinaryNode BuildCommunityInviteCodeNode(string jid) => BuildCommunityIq(jid, "get", new BinaryNode { tag = "invite" });

        internal static BinaryNode BuildCommunityRevokeInviteNode(string jid) => BuildCommunityIq(jid, "set", new BinaryNode { tag = "invite" });

        internal static BinaryNode BuildCommunityAcceptInviteNode(string code) =>
            BuildCommunityIq("@g.us", "set", new BinaryNode { tag = "invite", attrs = { ["code"] = code } });

        internal static BinaryNode BuildCommunityRevokeInviteV4Node(string communityJid, string invitedJid) => BuildCommunityIq(communityJid, "set", new BinaryNode
        {
            tag = "revoke",
            content = new[] { new BinaryNode { tag = "participant", attrs = { ["jid"] = invitedJid } } },
        });

        /// <summary>Baileys <c>communityAcceptInviteV4</c> request (<paramref name="admin"/> is the key's remote jid).</summary>
        internal static BinaryNode BuildCommunityAcceptInviteV4Node(Message.Types.GroupInviteMessage invite, string? admin) => BuildCommunityIq(invite.GroupJid, "set", new BinaryNode
        {
            tag = "accept",
            attrs = { ["code"] = invite.InviteCode, ["expiration"] = invite.InviteExpiration.ToString(), ["admin"] = admin ?? "" },
        });

        internal static BinaryNode BuildCommunityGetInviteInfoNode(string code) =>
            BuildCommunityIq("@g.us", "get", new BinaryNode { tag = "invite", attrs = { ["code"] = code } });

        /// <summary>Baileys <c>communityToggleEphemeral</c>: 0 turns disappearing messages off.</summary>
        internal static BinaryNode BuildCommunityToggleEphemeralNode(string jid, ulong ephemeralExpiration) => BuildCommunityIq(jid, "set",
            ephemeralExpiration != 0
                ? new BinaryNode { tag = "ephemeral", attrs = { ["expiration"] = ephemeralExpiration.ToString() } }
                : new BinaryNode { tag = "not_ephemeral" });

        internal static string SettingWire(GroupSetting setting) => setting.ToString().ToLowerInvariant();

        internal static BinaryNode BuildCommunitySettingUpdateNode(string jid, GroupSetting setting) =>
            BuildCommunityIq(jid, "set", new BinaryNode { tag = SettingWire(setting) });

        internal static string MemberAddModeWire(MemberAddMode mode) => mode == MemberAddMode.Admin_Add ? "admin_add" : "all_member_add";

        internal static BinaryNode BuildCommunityMemberAddModeNode(string jid, MemberAddMode mode) =>
            BuildCommunityIq(jid, "set", new BinaryNode { tag = "member_add_mode", content = MemberAddModeWire(mode) });

        internal static BinaryNode BuildCommunityJoinApprovalModeNode(string jid, MembershipApprovalMode mode) => BuildCommunityIq(jid, "set", new BinaryNode
        {
            tag = "membership_approval_mode",
            content = new[] { new BinaryNode { tag = "community_join", attrs = { ["state"] = mode == MembershipApprovalMode.On ? "on" : "off" } } },
        });

        // ---------------------------------------------------------------- result parsing

        /// <summary>The <c>sub_groups</c> part of Baileys <c>communityFetchLinkedGroups</c>.</summary>
        internal static List<LinkedGroupInfo> ParseLinkedGroups(BinaryNode result)
        {
            var linkedGroups = new List<LinkedGroupInfo>();
            var subGroupsNode = GetBinaryNodeChild(result, "sub_groups");
            if (subGroupsNode != null)
            {
                foreach (var groupNode in GetBinaryNodeChildren(subGroupsNode, "group"))
                {
                    var id = groupNode.getattr("id");
                    var creator = groupNode.getattr("creator");
                    linkedGroups.Add(new LinkedGroupInfo
                    {
                        Id = !string.IsNullOrEmpty(id) ? JidUtils.JidEncode(id, "g.us") : null,
                        Subject = groupNode.getattr("subject") ?? "",
                        Creation = long.TryParse(groupNode.getattr("creation"), out var creation) ? creation : null,
                        Owner = !string.IsNullOrEmpty(creator) ? JidUtils.JidNormalizedUser(creator) : null,
                        Size = long.TryParse(groupNode.getattr("size"), out var size) ? size : null,
                    });
                }
            }
            return linkedGroups;
        }

        /// <summary>Baileys <c>communityRequestParticipantsList</c> result: the attributes of each <c>membership_approval_request</c>.</summary>
        internal static List<Dictionary<string, string>> ParseRequestParticipantsList(BinaryNode result)
        {
            var node = GetBinaryNodeChild(result, "membership_approval_requests");
            return GetBinaryNodeChildren(node, "membership_approval_request").Select(v => v.attrs).ToList();
        }

        /// <summary>Baileys <c>communityRequestParticipantsUpdate</c> result.</summary>
        internal static List<CommunityParticipantResult> ParseRequestParticipantsUpdate(BinaryNode result, string action)
        {
            var node = GetBinaryNodeChild(result, "membership_requests_action");
            var nodeAction = GetBinaryNodeChild(node, action);
            return GetBinaryNodeChildren(nodeAction, "participant")
                .Select(p => new CommunityParticipantResult { Status = ErrorOr200(p), Jid = p.getattr("jid") })
                .ToList();
        }

        /// <summary>Baileys <c>communityParticipantsUpdate</c> result (with the participant node as <c>content</c>).</summary>
        internal static List<CommunityParticipantResult> ParseParticipantsUpdate(BinaryNode result, ParticipantAction action)
        {
            var node = GetBinaryNodeChild(result, ParticipantActionWire(action));
            return GetBinaryNodeChildren(node, "participant")
                .Select(p => new CommunityParticipantResult { Status = ErrorOr200(p), Jid = p.getattr("jid"), Content = p })
                .ToList();
        }

        private static string ErrorOr200(BinaryNode p) => !string.IsNullOrEmpty(p.getattr("error")) ? p.getattr("error")! : "200";

        /// <summary>
        /// Baileys <c>communityFetchAllParticipating</c> parsing: every <c>community</c> of the <c>communities</c> child, keyed by id.
        /// Deviation from Baileys: the server actually answers the <c>participating</c> query with <c>groups</c>/<c>group</c> nodes (no
        /// <c>communities</c> child), so when <c>communities</c> is absent the <c>groups</c> children are parsed with
        /// <see cref="GroupUtils.ExtractGroupMetadata"/> and only community parents (<c>parent</c> child, IsCommunity) are kept.
        /// </summary>
        internal static Dictionary<string, GroupMetadataModel> ParseAllParticipatingCommunities(BinaryNode result)
        {
            var data = new Dictionary<string, GroupMetadataModel>();
            var communitiesChild = GetBinaryNodeChild(result, "communities");
            if (communitiesChild != null)
            {
                foreach (var communityNode in GetBinaryNodeChildren(communitiesChild, "community"))
                {
                    var meta = CommunityUtils.ExtractCommunityMetadata(new BinaryNode { tag = "result", content = new[] { communityNode } });
                    data[meta.ID] = meta;
                }
                return data;
            }

            var groupsChild = GetBinaryNodeChild(result, "groups");
            if (groupsChild != null)
            {
                foreach (var groupNode in GetBinaryNodeChildren(groupsChild, "group"))
                {
                    var meta = GroupUtils.ExtractGroupMetadata(new BinaryNode { tag = "result", content = new[] { groupNode } });
                    if (meta.IsCommunity == true) data[meta.ID] = meta;
                }
            }
            return data;
        }

        /// <summary>The stub parameter Baileys builds with <c>JSON.stringify(authState.creds.me)</c> (undefined/empty fields omitted).</summary>
        internal static string SerializeMe(Types.Chats.ContactModel? me)
        {
            var obj = new JsonObject();
            if (me == null) return obj.ToJsonString();
            if (!string.IsNullOrEmpty(me.ID)) obj["id"] = me.ID;
            if (!string.IsNullOrEmpty(me.LID)) obj["lid"] = me.LID;
            if (!string.IsNullOrEmpty(me.Name)) obj["name"] = me.Name;
            return obj.ToJsonString();
        }

        // ---------------------------------------------------------------- operations

        private Task<BinaryNode> CommunityQuery(BinaryNode iq) => Query(iq);

        /// <summary>Baileys <c>communityMetadata</c>; also accepts the <c>group</c>-shaped answer WhatsApp really sends (see <see cref="CommunityUtils.ExtractCommunityMetadata"/>).</summary>
        public async Task<GroupMetadataModel> CommunityMetadata(string jid)
        {
            var result = await CommunityQuery(BuildCommunityMetadataNode(jid)).ConfigureAwait(false);
            return CommunityUtils.ExtractCommunityMetadata(result);
        }

        /// <summary>Baileys <c>communityFetchAllParticipating</c>: emits <c>groups.update</c> with all communities and returns them keyed by id.</summary>
        public async Task<Dictionary<string, GroupMetadataModel>> CommunityFetchAllParticipating()
        {
            var result = await Query(BuildCommunityFetchAllParticipatingNode()).ConfigureAwait(false);
            var data = ParseAllParticipatingCommunities(result);
            EV.Emit(BaileysEvents.GroupsUpdate, (IReadOnlyList<GroupMetadataModel>)data.Values.ToList());
            return data;
        }

        /// <summary>Baileys <c>parseGroupResult</c>: the metadata of the <c>group</c> child of a create result, or null (errors are logged, not thrown).</summary>
        private async Task<GroupMetadataModel?> ParseGroupResult(BinaryNode node)
        {
            Logger.Info(new { node }, "parseGroupResult");
            var groupNode = GetBinaryNodeChild(node, "group");
            if (groupNode != null)
            {
                try
                {
                    return await GroupMetaData($"{groupNode.getattr("id")}@g.us").ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Logger.Error(error, "Error parsing group metadata");
                    return null;
                }
            }

            return null;
        }

        /// <summary>Baileys <c>communityCreate</c>: creates a community with a description; returns its metadata (null when it could not be read).</summary>
        public async Task<GroupMetadataModel?> CommunityCreate(string subject, string? body = null)
        {
            var descriptionId = GenerateMessageID();
            descriptionId = descriptionId.Substring(0, Math.Min(12, descriptionId.Length));
            var result = await CommunityQuery(BuildCommunityCreateNode(subject, body, descriptionId)).ConfigureAwait(false);
            return await ParseGroupResult(result).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>communityCreateGroup</c>: creates a group inside the community.</summary>
        public async Task<GroupMetadataModel?> CommunityCreateGroup(string subject, IEnumerable<string> participants, string parentCommunityJid)
        {
            var result = await CommunityQuery(BuildCommunityCreateGroupNode(subject, participants, parentCommunityJid, GenerateMessageIDV2())).ConfigureAwait(false);
            return await ParseGroupResult(result).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>communityLeave</c>.</summary>
        public async Task CommunityLeave(string id) => await CommunityQuery(BuildCommunityLeaveNode(id)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityUpdateSubject</c>.</summary>
        public async Task CommunityUpdateSubject(string jid, string subject) => await CommunityQuery(BuildCommunityUpdateSubjectNode(jid, subject)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityLinkGroup</c>.</summary>
        public async Task CommunityLinkGroup(string groupJid, string parentCommunityJid) =>
            await CommunityQuery(BuildCommunityLinkGroupNode(groupJid, parentCommunityJid)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityUnlinkGroup</c>.</summary>
        public async Task CommunityUnlinkGroup(string groupJid, string parentCommunityJid) =>
            await CommunityQuery(BuildCommunityUnlinkGroupNode(groupJid, parentCommunityJid)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityFetchLinkedGroups</c>: accepts the jid of a community or of one of its sub groups.</summary>
        public async Task<CommunityLinkedGroups> CommunityFetchLinkedGroups(string jid)
        {
            var communityJid = jid;
            var isCommunity = false;

            // Try to determine if it is a subgroup or a community
            var metadata = await GroupMetaData(jid).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(metadata.LinkedParent))
            {
                // It is a subgroup, get the community jid
                communityJid = metadata.LinkedParent;
            }
            else
            {
                // It is a community
                isCommunity = true;
            }

            var result = await CommunityQuery(BuildCommunityLinkedGroupsNode(communityJid)).ConfigureAwait(false);
            return new CommunityLinkedGroups
            {
                CommunityJid = communityJid,
                IsCommunity = isCommunity,
                LinkedGroups = ParseLinkedGroups(result),
            };
        }

        /// <summary>Baileys <c>communityRequestParticipantsList</c>.</summary>
        public async Task<List<Dictionary<string, string>>> CommunityRequestParticipantsList(string jid) =>
            ParseRequestParticipantsList(await CommunityQuery(BuildCommunityRequestParticipantsListNode(jid)).ConfigureAwait(false));

        /// <summary>Baileys <c>communityRequestParticipantsUpdate</c>: <paramref name="action"/> is <c>approve</c> or <c>reject</c>.</summary>
        public async Task<List<CommunityParticipantResult>> CommunityRequestParticipantsUpdate(string jid, IEnumerable<string> participants, string action) =>
            ParseRequestParticipantsUpdate(await CommunityQuery(BuildCommunityRequestParticipantsUpdateNode(jid, participants, action)).ConfigureAwait(false), action);

        /// <summary>Baileys <c>communityParticipantsUpdate</c>.</summary>
        public async Task<List<CommunityParticipantResult>> CommunityParticipantsUpdate(string jid, IEnumerable<string> participants, ParticipantAction action) =>
            ParseParticipantsUpdate(await CommunityQuery(BuildCommunityParticipantsUpdateNode(jid, participants, action)).ConfigureAwait(false), action);

        /// <summary>Baileys <c>communityUpdateDescription</c>: null or empty deletes the description.</summary>
        public async Task CommunityUpdateDescription(string jid, string? description = null)
        {
            var metadata = await CommunityMetadata(jid).ConfigureAwait(false);
            await CommunityQuery(BuildCommunityUpdateDescriptionNode(jid, description, metadata.DescID, GenerateMessageID())).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>communityInviteCode</c>.</summary>
        public async Task<string?> CommunityInviteCode(string jid) =>
            GetBinaryNodeChild(await CommunityQuery(BuildCommunityInviteCodeNode(jid)).ConfigureAwait(false), "invite")?.getattr("code");

        /// <summary>Baileys <c>communityRevokeInvite</c>: returns the new invite code.</summary>
        public async Task<string?> CommunityRevokeInvite(string jid) =>
            GetBinaryNodeChild(await CommunityQuery(BuildCommunityRevokeInviteNode(jid)).ConfigureAwait(false), "invite")?.getattr("code");

        /// <summary>Baileys <c>communityAcceptInvite</c>: returns the jid of the joined community.</summary>
        public async Task<string?> CommunityAcceptInvite(string code) =>
            GetBinaryNodeChild(await CommunityQuery(BuildCommunityAcceptInviteNode(code)).ConfigureAwait(false), "community")?.getattr("jid");

        /// <summary>Baileys <c>communityRevokeInviteV4</c>: revokes the v4 invite sent to <paramref name="invitedJid"/>.</summary>
        public async Task<bool> CommunityRevokeInviteV4(string communityJid, string invitedJid)
        {
            var result = await CommunityQuery(BuildCommunityRevokeInviteV4Node(communityJid, invitedJid)).ConfigureAwait(false);
            return result != null;
        }

        /// <summary><see cref="CommunityAcceptInviteV4(MessageKey, Message.Types.GroupInviteMessage)"/> given only the jid of the person who sent the invite.</summary>
        public Task<string?> CommunityAcceptInviteV4(string senderJid, Message.Types.GroupInviteMessage inviteMessage) =>
            CommunityAcceptInviteV4(new MessageKey { RemoteJid = senderJid }, inviteMessage);

        /// <summary>
        /// Baileys <c>communityAcceptInviteV4</c> (buffered): accepts a community invite message. When the full message key is given the invite
        /// message is updated to expired; a participant-add stub message is upserted. Returns the <c>from</c> of the result.
        /// </summary>
        public Task<string?> CommunityAcceptInviteV4(MessageKey key, Message.Types.GroupInviteMessage inviteMessage) =>
            EV.CreateBufferedFunction<MessageKey, Message.Types.GroupInviteMessage, string?>(CommunityAcceptInviteV4Core)(key, inviteMessage);

        private async Task<string?> CommunityAcceptInviteV4Core(MessageKey key, Message.Types.GroupInviteMessage inviteMessage)
        {
            var results = await CommunityQuery(BuildCommunityAcceptInviteV4Node(inviteMessage, key.RemoteJid)).ConfigureAwait(false);
            await ApplyAcceptedInviteV4(key, inviteMessage).ConfigureAwait(false);
            return results.getattr("from");
        }

        /// <summary>The local effects of an accepted v4 invite: the invite message is marked expired (when the full key is known) and the participant-add stub message is upserted.</summary>
        internal async Task ApplyAcceptedInviteV4(MessageKey key, Message.Types.GroupInviteMessage inviteMessage)
        {
            // if we have the full message key, update the invite message to be expired
            if (!string.IsNullOrEmpty(key.Id))
            {
                var expired = inviteMessage.Clone();
                expired.InviteExpiration = 0;
                expired.InviteCode = "";
                EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)new List<MessageUpdate>
                {
                    new MessageUpdate
                    {
                        Key = key,
                        Update = new MessageUpdateModel
                        {
                            Key = key,
                            Message = new Message { GroupInviteMessage = expired },
                        },
                    },
                });
            }

            // generate the community add message
            var stub = new WebMessageInfo
            {
                Key = new MessageKey
                {
                    RemoteJid = inviteMessage.GroupJid,
                    Id = GenerateMessageIDV2(Creds?.Me?.ID),
                    FromMe = false,
                    Participant = key.RemoteJid, // TODO (Baileys): investigate if this makes any sense at all
                },
                MessageStubType = WebMessageInfo.Types.StubType.GroupParticipantAdd,
                Participant = key.RemoteJid,
                MessageTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            stub.MessageStubParameters.Add(SerializeMe(Creds?.Me));
            await UpsertMessage(stub, MessageEventType.Notify).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>communityGetInviteInfo</c>.</summary>
        public async Task<GroupMetadataModel> CommunityGetInviteInfo(string code) =>
            CommunityUtils.ExtractCommunityMetadata(await CommunityQuery(BuildCommunityGetInviteInfoNode(code)).ConfigureAwait(false));

        /// <summary>Baileys <c>communityToggleEphemeral</c>: 0 disables disappearing messages.</summary>
        public async Task CommunityToggleEphemeral(string jid, ulong ephemeralExpiration) =>
            await CommunityQuery(BuildCommunityToggleEphemeralNode(jid, ephemeralExpiration)).ConfigureAwait(false);

        /// <summary>Baileys <c>communitySettingUpdate</c> (<c>announcement</c>, <c>not_announcement</c>, <c>locked</c>, <c>unlocked</c>).</summary>
        public async Task CommunitySettingUpdate(string jid, GroupSetting setting) =>
            await CommunityQuery(BuildCommunitySettingUpdateNode(jid, setting)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityMemberAddMode</c> (<c>admin_add</c> / <c>all_member_add</c>).</summary>
        public async Task CommunityMemberAddMode(string jid, MemberAddMode mode) =>
            await CommunityQuery(BuildCommunityMemberAddModeNode(jid, mode)).ConfigureAwait(false);

        /// <summary>Baileys <c>communityJoinApprovalMode</c>.</summary>
        public async Task CommunityJoinApprovalMode(string jid, MembershipApprovalMode mode) =>
            await CommunityQuery(BuildCommunityJoinApprovalModeNode(jid, mode)).ConfigureAwait(false);
    }
}
