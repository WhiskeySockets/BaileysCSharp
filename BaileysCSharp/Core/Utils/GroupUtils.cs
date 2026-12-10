using System.Text.Json.Nodes;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys v7 group parsing (groups.ts <c>extractGroupMetadata</c>, participant objects of messages-recv.ts / process-message.ts).</summary>
    public static class GroupUtils
    {
        /// <summary>Baileys <c>extractGroupMetadata</c>: LID-aware (addressing mode, PN/LID/username fields) group metadata of a <c>group</c> node.</summary>
        public static GroupMetadataModel ExtractGroupMetadata(BinaryNode result)
        {
            var group = GetBinaryNodeChild(result, "group");
            if (group == null)
            {
                // Mirror WAWeb: surface server/client errors with their code+text instead of crashing.
                var errorNode = GetBinaryNodeChild(result, "error");
                if (errorNode != null)
                {
                    var code = !string.IsNullOrEmpty(errorNode.getattr("code")) ? int.Parse(errorNode.getattr("code")!) : 500;
                    var text = !string.IsNullOrEmpty(errorNode.getattr("text")) ? errorNode.getattr("text")! : "group metadata query failed";
                    throw new Boom(text, new BoomData(code) { Payload = errorNode });
                }

                throw new Boom("Invalid group metadata response: missing <group> node", new BoomData(500) { Payload = result });
            }

            var rawId = group.getattr("id");
            if (string.IsNullOrEmpty(rawId))
            {
                throw new Boom("Invalid group metadata response: missing group id", new BoomData(500) { Payload = group });
            }

            var descChild = GetBinaryNodeChild(group, "description");
            string? desc = null, descId = null, descOwner = null, descOwnerPn = null, descOwnerUsername = null;
            ulong? descTime = null;
            if (descChild != null)
            {
                desc = GetBinaryNodeChildString(descChild, "body");
                descOwner = NormalizedOrNull(descChild.getattr("participant"));
                descOwnerPn = NormalizedOrNull(descChild.getattr("participant_pn"));
                descOwnerUsername = NullIfEmpty(descChild.getattr("participant_username"));
                descTime = descChild.getattr("t").ToUInt64();
                descId = descChild.getattr("id");
            }

            var groupId = rawId.Contains('@') ? rawId : JidUtils.JidEncode(rawId, "g.us");
            var eph = GetBinaryNodeChild(group, "ephemeral")?.getattr("expiration");
            var participantNodes = GetBinaryNodeChildren(group, "participant");
            var sizeAttr = group.getattr("size");

            return new GroupMetadataModel
            {
                ID = groupId,
                Notify = group.getattr("notify"),
                AddressingMode = group.getattr("addressing_mode") == "lid" ? "lid" : "pn",
                Subject = group.getattr("subject"),
                SubjectOwner = group.getattr("s_o"),
                SubjectOwnerPn = group.getattr("s_o_pn"),
                SubjectOwnerUsername = group.getattr("s_o_username"),
                SubjectTime = group.getattr("s_t").ToUInt64(),
                Size = !string.IsNullOrEmpty(sizeAttr) ? sizeAttr.ToUInt64() : (ulong)participantNodes.Length,
                Creation = group.getattr("creation").ToUInt64(),
                Owner = NormalizedOrNull(group.getattr("creator")),
                OwnerPn = NormalizedOrNull(group.getattr("creator_pn")),
                OwnerUsername = NullIfEmpty(group.getattr("creator_username")),
                OwnerCountryCode = group.getattr("creator_country_code"),
                Desc = desc,
                DescID = descId,
                DescOwner = descOwner,
                DescOwnerPn = descOwnerPn,
                DescOwnerUsername = descOwnerUsername,
                DescTime = descTime,
                LinkedParent = NullIfEmpty(GetBinaryNodeChild(group, "linked_parent")?.getattr("jid")),
                Restrict = GetBinaryNodeChild(group, "locked") != null,
                Announce = GetBinaryNodeChild(group, "announcement") != null,
                IsCommunity = GetBinaryNodeChild(group, "parent") != null,
                IsCommunityAnnounce = GetBinaryNodeChild(group, "default_sub_group") != null,
                JoinApprovalMode = GetBinaryNodeChild(group, "membership_approval_mode") != null,
                MemberAddMode = GetBinaryNodeChildString(group, "member_add_mode") == "all_member_add",
                MemberShareGroupHistoryMode = NullIfEmpty(GetBinaryNodeChildString(group, "member_share_group_history_mode")),
                Participants = participantNodes.Select(ParseParticipant).ToArray(),
                EphemeralDuration = !string.IsNullOrEmpty(eph) ? eph.ToUInt64() : null,
            };
        }

        /// <summary>The participant objects of a notification child (<c>add</c>, <c>remove</c>, <c>promote</c>, ...): same mapping as the group metadata participants.</summary>
        public static List<GroupParticipantModel> ParseParticipants(BinaryNode child)
            => GetBinaryNodeChildren(child, "participant").Select(ParseParticipant).ToList();

        /// <summary>One <c>participant</c> node: PN/LID cross references are only kept when they are of the other kind (Baileys).</summary>
        public static GroupParticipantModel ParseParticipant(BinaryNode node)
        {
            var jid = node.getattr("jid");
            var phoneNumber = node.getattr("phone_number");
            var lid = node.getattr("lid");
            return new GroupParticipantModel
            {
                ID = jid!,
                PhoneNumber = JidUtils.IsLidUser(jid ?? "") && JidUtils.IsPnUser(phoneNumber) ? phoneNumber : null,
                Lid = JidUtils.IsPnUser(jid) && JidUtils.IsLidUser(lid ?? "") ? lid : null,
                Username = NullIfEmpty(node.getattr("participant_username")) ?? NullIfEmpty(node.getattr("username")),
                ParticipantType = NullIfEmpty(node.getattr("type")),
            };
        }

        /// <summary>Baileys <c>JSON.stringify(participant)</c> of a stub parameter: <c>id</c>, <c>phoneNumber</c>, <c>lid</c>, <c>username</c> (undefined fields omitted) and <c>admin</c> (null when none).</summary>
        public static string SerializeParticipant(GroupParticipantModel p)
        {
            var obj = new JsonObject { ["id"] = p.ID };
            if (p.PhoneNumber != null) obj["phoneNumber"] = p.PhoneNumber;
            if (p.Lid != null) obj["lid"] = p.Lid;
            if (p.Username != null) obj["username"] = p.Username;
            obj["admin"] = p.ParticipantType;
            return obj.ToJsonString();
        }

        /// <summary>
        /// Reads a participant stub parameter: Baileys v7's JSON object, or (older stored messages, history sync) a plain jid.
        /// </summary>
        public static GroupParticipantModel ParseStubParticipant(string parameter)
        {
            if (parameter.TrimStart().StartsWith('{'))
            {
                try
                {
                    var obj = JsonNode.Parse(parameter)?.AsObject();
                    if (obj != null)
                    {
                        return new GroupParticipantModel
                        {
                            ID = obj["id"]?.GetValue<string>() ?? "",
                            PhoneNumber = obj["phoneNumber"]?.GetValue<string>(),
                            Lid = obj["lid"]?.GetValue<string>(),
                            Username = obj["username"]?.GetValue<string>(),
                            ParticipantType = obj["admin"]?.GetValue<string>(),
                        };
                    }
                }
                catch (System.Text.Json.JsonException) { }
                catch (InvalidOperationException) { }
            }
            return new GroupParticipantModel { ID = parameter };
        }

        /// <summary>Baileys <c>JSON.stringify({ lid, pn })</c> (join request stub parameter; undefined values are omitted).</summary>
        public static string SerializeJoinRequestParticipant(string? lid, string? pn)
        {
            var obj = new JsonObject();
            if (lid != null) obj["lid"] = lid;
            if (pn != null) obj["pn"] = pn;
            return obj.ToJsonString();
        }

        /// <summary>Reads the <c>{lid, pn}</c> join request stub parameter.</summary>
        public static (string? Lid, string? Pn) ParseJoinRequestParticipant(string parameter)
        {
            try
            {
                var obj = JsonNode.Parse(parameter)?.AsObject();
                return (obj?["lid"]?.GetValue<string>(), obj?["pn"]?.GetValue<string>());
            }
            catch (System.Text.Json.JsonException)
            {
                return (parameter, null);
            }
            catch (InvalidOperationException)
            {
                return (parameter, null);
            }
        }

        /// <summary>The addresses (id, phone number, LID) of a participant stub parameter, for "is it me" checks.</summary>
        public static IEnumerable<string> ParticipantAddresses(GroupParticipantModel p)
        {
            if (!string.IsNullOrEmpty(p.ID)) yield return p.ID;
            if (!string.IsNullOrEmpty(p.PhoneNumber)) yield return p.PhoneNumber;
            if (!string.IsNullOrEmpty(p.Lid)) yield return p.Lid;
        }

        private static string? NormalizedOrNull(string? jid) => string.IsNullOrEmpty(jid) ? null : JidUtils.JidNormalizedUser(jid);

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
