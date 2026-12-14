using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Json;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.ProcessMessageUtil;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;
using System.Text.Json.Serialization;
using System;
using static BaileysCSharp.Core.Types.Newsletters.NewsletterSettings;
using static BaileysCSharp.Core.Types.Newsletters.NewsletterMetaData;
using System.Reflection.Metadata;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Socket
{

    public abstract class NewsletterSocket : GroupSocket
    {
        public const string queryMexFetchNewsletterEnforcementsJobQuery = "8232776406750176";
        public const string WAWebMexAdminCountNewsletterJobMutation = QueryIds.ADMIN_COUNT;
        public const string queryRecommendedNewsletters = "7263823273662354";
        public const string queryNewslettersDirectory = "";
        public const string querySubscribedNewsletters = "";
        public const string queryNewsletterSubscribers = "";


        public const string WAWebMexMetaDataNewsletterJobMutation = QueryIds.METADATA;

        public const string WAWebMexMuteNewsletterJobMutation = QueryIds.MUTE;
        public const string WAWebMexUnmuteNewsletterJobMutation = QueryIds.UNMUTE;
        public const string WAWebMexUpdateNewsletterJobMutation = QueryIds.UPDATE_METADATA;
        public const string WAWebMexCreateNewsletterJobMutation = QueryIds.CREATE;
        public const string WAWebMexDeleteNewsletterJobMutation = QueryIds.DELETE;
        public const string WAWebMexUnfollowNewsletter = QueryIds.UNFOLLOW;
        public const string WAWebMexFollowNewsletter = QueryIds.FOLLOW;





        public NewsletterSocket([NotNull] SocketConfig config) : base(config)
        {
        }

        public async Task AcceptTOSNotice()
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    { "id", GenerateMessageTag() },
                    {"to", S_WHATSAPP_NET },
                    {"type", "set" },
                    {"xmlns","tos" }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "notice",
                        attrs =
                        {
                            {"id","20601218" },
                            {"stage","5" }
                        }
                    }
                }
            };
            var result = await Query(node);
            var notice = GetBinaryNodeChild(result, "notice");

        }

        private static readonly JsonSerializerOptions NewsletterJsonOptions = new()
        {
            Converters =
            {
                new InterfaceConverter<INewsletterInputParams>(),
                new InterfaceConverter<INewsletterVariable>(),
            },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>
        /// Sends a newsletter MEX query (the generic <c>w:mex</c> request of <see cref="WMexUtil"/> with the newsletter JSON options) and returns
        /// the raw response; the callers read <c>result</c> and keep their lenient handling of missing data. See <see cref="BaseSocket.ExecuteWMexQuery{T}"/>
        /// for the strict variant.
        /// </summary>
        private Task<BinaryNode> NewsletterWMexQuery(string queryId, INewsletterVariable? input = null)
        {
            return Query(WMexUtil.BuildQueryNode(input, queryId, GenerateMessageTag(), NewsletterJsonOptions));
        }

        private async Task<BinaryNode> NewsletterQuery(string jid, string type, BinaryNode[] content)
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    { "id", GenerateMessageTag() },
                    { "to", jid },
                    { "type", type },
                    { "xmlns", "newsletter" }
                },
                content = content
            };
            var result = await Query(node);
            return result;
        }




        public async Task<Xwa2NewslettersRecommended> QueryRecommendedNewsletters()
        {
            var @params = new NewsletterVariable()
            {
                Input = new NewsletterRecommendedInput()
                {
                    CountryCodes = new List<string> { "ZA" },
                    Limit = 20
                }
            };
            var result = await NewsletterWMexQuery(queryRecommendedNewsletters, @params);
            var content = GetBinaryNodeChild(result, "result");
            var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());

            var newsletterResult = JsonSerializer.Deserialize<QueryNewsletterRecommendedResult>(jsonResult);
            return newsletterResult?.Data?.Xwa2NewslettersRecommended;
        }


        public async Task<long> SubscribeNewsletterUpdates(string jid)
        {
            var result = await NewsletterQuery(jid, "set", [new BinaryNode() {
                tag = "live_updates"
            }]);
            var live_updates = GetBinaryNodeChild(result, "live_updates")?.getattr("duration");
            if (live_updates != null)
            {
                return Convert.ToInt64(live_updates);
            }

            return -1;
        }

        public async Task<long> NewsletterReactionMode(string jid, NewsletterReactionMode mode)
        {
            var @params = new NewsletterVariable()
            {
                NewsletterID = jid,
                Updates = new NewsletterUpdateParamType()
                {
                    Settings = new NewsletterSettings()
                    {
                        ReactionMode = mode
                    }
                }
            };
            var result = await NewsletterWMexQuery(WAWebMexUpdateNewsletterJobMutation, @params);
            return -1;
        }

        /// <summary>Baileys <c>newsletterCreate</c>: creates a channel (without a picture; <c>picture</c> and <c>preview</c> come back null) and returns its metadata.</summary>
        public async Task<NewsletterMetaData> NewsletterCreate(string channelName, string? description = null)
        {
            var result = await NewsletterWMexQuery(WAWebMexCreateNewsletterJobMutation, new NewsletterVariable()
            {
                Input = new CreateNewsletterInput()
                {
                    Name = channelName,
                    Description = description!,
                }
            });
            var created = ParseNewsletterCreateResult(result);
            EV.Emit(Events.EmitType.Upsert, created);
            return created;
        }

        /// <summary>
        /// The channel of a create response. A response without a channel id (a null create) is a <see cref="Boom"/> instead of a null reference
        /// later on (#3087); a channel created without a picture or description has those fields null.
        /// </summary>
        internal static NewsletterMetaData ParseNewsletterCreateResult(BinaryNode result)
        {
            var content = GetBinaryNodeChild(result, "result");
            NewsletterMetaData? created = null;
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                created = JsonSerializer.Deserialize<NewsletterActionResult>(jsonResult)?.Data?.Xwa2NewsletterCreate;
            }

            if (created == null || string.IsNullOrEmpty(created.Id))
            {
                throw new Boom("Failed to create newsletter, the response has no id", new BoomData(400));
            }

            return created;
        }



        public async Task<bool> NewsletterFollow(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexFollowNewsletter, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                return true;
            }
            return false;
        }

        public async Task<bool> NewsletterUnFollow(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexUnfollowNewsletter, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                return true;
            }
            return false;
        }

        public async Task<bool> NewsletterMute(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexMuteNewsletterJobMutation, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                return true;
            }
            return false;
        }

        public async Task<bool> NewsletterUnMute(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexUnmuteNewsletterJobMutation, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                return true;
            }
            return false;
        }
        //newsletterUpdatePicture,
        //newsletterRemovePicture,

        public async Task<NewsletterMetaData> NewsletterUpdateName(string jid, string name)
        {
            var @params = new NewsletterVariable()
            {
                NewsletterID = jid,
                Updates = new NewsletterUpdateParamType()
                {
                    Name = name
                }
            };
            var result = await NewsletterWMexQuery(WAWebMexUpdateNewsletterJobMutation, @params);
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                var createResult = JsonSerializer.Deserialize<NewsletterActionResult>(jsonResult);
                if (createResult != null)
                {
                    EV.Emit(Events.EmitType.Update, createResult.Data.Xwa2NewsletterCreate);
                    return createResult.Data.Xwa2NewsletterCreate;
                }
            }
            return default;
        }


        public async Task<NewsletterMetaData> NewsletterUpdateDescription(string jid, string description)
        {
            var @params = new NewsletterVariable()
            {
                NewsletterID = jid,
                Updates = new NewsletterUpdateParamType()
                {
                    Description = description
                }
            };
            var result = await NewsletterWMexQuery(WAWebMexUpdateNewsletterJobMutation, @params);
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                var createResult = JsonSerializer.Deserialize<NewsletterActionResult>(jsonResult);
                if (createResult != null)
                {
                    EV.Emit(Events.EmitType.Update, createResult.Data.Xwa2NewsletterCreate);
                    return createResult.Data.Xwa2NewsletterCreate;
                }
            }
            return default;
        }

        /// <summary>
        /// Baileys v7 <c>newsletterMetadata</c>: sends <c>fetch_creation_time</c>, <c>fetch_full_image</c> and <c>fetch_viewer_metadata</c> as true so the
        /// result carries <c>viewer_metadata</c> (role, mute), the creation time and the picture.
        /// </summary>
        public async Task<NewsletterMetaData> NewsletterMetadata(string key, NewsletterMetaDataType type)
        {
            var result = await NewsletterWMexQuery(WAWebMexMetaDataNewsletterJobMutation, BuildNewsletterMetadataVariables(key, type));
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                var queryResult = JsonSerializer.Deserialize<QueryNewsletterResult>(jsonResult);
                return queryResult?.Data?.Xwa2Newsletter;
            }
            return default;
        }

        internal static NewsletterMetadataVariable BuildNewsletterMetadataVariables(string key, NewsletterMetaDataType type) => new()
        {
            Input = new NewsletterQueryInput { Key = key, Type = type.ToString() },
            FetchCreationTime = true,
            FetchFullImage = true,
            FetchViewerMetadata = true,
        };

        internal static string SerializeNewsletterVariables(INewsletterVariable variables)
            => JsonSerializer.Serialize(variables, variables.GetType(), NewsletterJsonOptions);

        public async Task<long> NewsletterAdminCount(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexAdminCountNewsletterJobMutation, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                var adminCount = JsonSerializer.Deserialize<NewsletterAdminCountResult>(jsonResult);
                return adminCount?.Data.Xwa2NewsletterAdmin.AdminCount ?? -1;
            }

            return -1;
        }

        /// <summary>
        /// Baileys <c>newsletterSubscribers</c> (<c>{ subscribers: number }</c>). Deviation: Baileys v7 sends <c>QueryIds.SUBSCRIBERS</c>, but that id is
        /// answered with an <c>xwa2_newsletter_admin</c> payload (no subscriber data) so it always fails. This implementation instead reads
        /// <c>thread_metadata.subscribers_count</c> from <see cref="NewsletterMetadata"/> (by JID).
        /// </summary>
        public async Task<NewsletterSubscribersResult> NewsletterSubscribers(string jid)
        {
            var metadata = await NewsletterMetadata(jid, NewsletterMetaDataType.JID);
            return SubscribersFromMetadata(metadata);
        }

        internal static NewsletterSubscribersResult SubscribersFromMetadata(NewsletterMetaData? metadata)
        {
            if (metadata?.Thread == null)
                throw new Boom("Unexpected response structure for newsletter subscribers");
            _ = int.TryParse(metadata.Thread.SubscribersCount, out var count);
            return new NewsletterSubscribersResult(count);
        }

        /// <summary>Baileys <c>newsletterChangeOwner</c>.</summary>
        public Task NewsletterChangeOwner(string jid, string newOwnerJid)
            => ExecuteWMexQuery<JsonElement?>(new Dictionary<string, object?> { ["newsletter_id"] = jid, ["user_id"] = newOwnerJid }, QueryIds.CHANGE_OWNER, XWAPaths.xwa2_newsletter_change_owner);

        /// <summary>Baileys <c>newsletterDemote</c>.</summary>
        public Task NewsletterDemote(string jid, string userJid)
            => ExecuteWMexQuery<JsonElement?>(new Dictionary<string, object?> { ["newsletter_id"] = jid, ["user_id"] = userJid }, QueryIds.DEMOTE, XWAPaths.xwa2_newsletter_demote);

        /// <summary>Baileys <c>newsletterRemovePicture</c> (<c>newsletterUpdate(jid, { picture: '' })</c>).</summary>
        public Task NewsletterRemovePicture(string jid)
            => ExecuteWMexQuery<JsonElement?>(NewsletterUpdateVariables(jid, new Dictionary<string, object?> { ["picture"] = "" }), QueryIds.UPDATE_METADATA, "xwa2_newsletter_update");

        private static Dictionary<string, object?> NewsletterJidVariables(string jid) => new() { ["newsletter_id"] = jid };

        private static Dictionary<string, object?> NewsletterUpdateVariables(string jid, Dictionary<string, object?> updates)
        {
            // Baileys: updates: { ...updates, settings: null }
            updates["settings"] = null;
            return new Dictionary<string, object?> { ["newsletter_id"] = jid, ["updates"] = updates };
        }

        /// <summary>Baileys <c>newsletterReactMessage</c>: reacts with <paramref name="reaction"/>, or removes the reaction when it is null or empty.</summary>
        public Task NewsletterReactMessage(string jid, string serverId, string? reaction = null)
            => Query(BuildNewsletterReactNode(jid, serverId, reaction, GenerateMessageTag()));

        internal static BinaryNode BuildNewsletterReactNode(string jid, string serverId, string? reaction, string id)
        {
            var attrs = new Dictionary<string, string> { ["to"] = jid };
            if (string.IsNullOrEmpty(reaction)) attrs["edit"] = "7";
            attrs["type"] = "reaction";
            attrs["server_id"] = serverId;
            attrs["id"] = id;
            return new BinaryNode("message")
            {
                attrs = attrs,
                content = new[]
                {
                    new BinaryNode("reaction") { attrs = string.IsNullOrEmpty(reaction) ? new Dictionary<string, string>() : new Dictionary<string, string> { ["code"] = reaction } },
                },
            };
        }

        /// <summary>
        /// Baileys <c>newsletterFetchMessages</c>. Sends the shape that works live: <c>iq xmlns=newsletter type=get to=s.whatsapp.net</c> with
        /// <c>&lt;messages type="jid" jid=... count=... [before] [after]/&gt;</c>; the v7 <c>message_updates</c> shape sent to the channel jid is never answered.
        /// The legacy <c>messages</c> shape has no <c>since</c>; a non-zero <paramref name="since"/> is sent as <c>before</c> (as upstream's fix does).
        /// Use <see cref="NewsletterFetchParser.ParseFetchedMessages"/> to read the result.
        /// </summary>
        public Task<BinaryNode> NewsletterFetchMessages(string jid, int count, long? since = null, long? after = null)
            => Query(BuildNewsletterFetchMessagesNode("jid", jid, count, since, after, GenerateMessageTag()));

        /// <summary>Baileys v6 <c>newsletterFetchMessages(type, key, count, after)</c>; <paramref name="type"/> is "jid" or "invite" (key attribute <c>jid</c> / <c>key</c>).</summary>
        public Task<BinaryNode> NewsletterFetchMessages(string type, string key, int count, long? after = null)
            => Query(BuildNewsletterFetchMessagesNode(type, key, count, null, after, GenerateMessageTag()));

        internal static BinaryNode BuildNewsletterFetchMessagesNode(string type, string key, int count, long? before, long? after, string id)
        {
            var attrs = new Dictionary<string, string>
            {
                ["type"] = type,
                [type == "invite" ? "key" : "jid"] = key,
                ["count"] = count.ToString(),
            };
            if (before.HasValue && before.Value != 0) attrs["before"] = before.Value.ToString();
            if (after.HasValue && after.Value != 0) attrs["after"] = after.Value.ToString();
            return new BinaryNode("iq")
            {
                attrs = { ["id"] = id, ["type"] = "get", ["to"] = S_WHATSAPP_NET, ["xmlns"] = "newsletter" },
                content = new[] { new BinaryNode("messages") { attrs = attrs } },
            };
        }

        /// <summary>
        /// Baileys v6 <c>newsletterFetchUpdates</c>: <c>iq xmlns=newsletter type=get to=&lt;jid&gt;</c> with <c>&lt;message_updates count [after] [since]/&gt;</c>.
        /// Unverified live: the server did not answer this shape in diagnostics (timed out).
        /// </summary>
        public Task<BinaryNode> NewsletterFetchUpdates(string jid, int count, long? after = null, long? since = null)
            => Query(BuildNewsletterFetchUpdatesNode(jid, count, after, since, GenerateMessageTag()));

        internal static BinaryNode BuildNewsletterFetchUpdatesNode(string jid, int count, long? after, long? since, string id)
        {
            var attrs = new Dictionary<string, string> { ["count"] = count.ToString() };
            if (after.HasValue && after.Value != 0) attrs["after"] = after.Value.ToString();
            if (since.HasValue) attrs["since"] = since.Value.ToString();
            return new BinaryNode("iq")
            {
                attrs = { ["id"] = id, ["type"] = "get", ["xmlns"] = "newsletter", ["to"] = jid },
                content = new[] { new BinaryNode("message_updates") { attrs = attrs } },
            };
        }

        public async Task<bool> NewsletterDelete(string jid)
        {
            var result = await NewsletterWMexQuery(WAWebMexDeleteNewsletterJobMutation, new NewsletterVariable()
            {
                NewsletterID = jid,
            });
            var content = GetBinaryNodeChild(result, "result");
            if (content != null)
            {
                var jsonResult = Encoding.UTF8.GetString(content.ToByteArray());
                EV.Emit(Events.EmitType.Delete, new NewsletterMetaData()
                {
                    Id = jid,
                });
                return true;
            }
            return false;
        }



    }
}
