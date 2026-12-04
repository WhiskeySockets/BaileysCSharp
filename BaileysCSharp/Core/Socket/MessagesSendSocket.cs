using Proto;
using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAUSync;
using static BaileysCSharp.Core.Utils.MessageUtil;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.WABinary.Constants;
using static BaileysCSharp.Core.Utils.ValidateConnectionUtil;
using static BaileysCSharp.Core.Utils.SignalUtils;
using System.Collections.Generic;
using Google.Protobuf;
using BaileysCSharp.Core.Signal.LibSignal;
using Org.BouncyCastle.Asn1.X509;

namespace BaileysCSharp.Core.Socket
{

    public abstract class MessagesSendSocket : GroupSocket
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                RetryManager.Dispose();
            }
        }

        public MediaConnInfo CurrentMedia { get; set; }

        // usync device lists (Baileys userDevicesCache, DEFAULT_CACHE_TTLS.USER_DEVICES = 5 min)
        private readonly TtlSignalCache userDevicesCache = new TtlSignalCache();

        /// <summary>Retry counters and the recent-sent-messages cache (Baileys <c>messageRetryManager</c>).</summary>
        protected MessageRetryManager RetryManager { get; }

        public MessagesSendSocket([NotNull] SocketConfig config) : base(config)
        {
            RetryManager = new MessageRetryManager(config.Logger, config.MaxMsgRetryCount, config.TimeProvider);
        }

        /// <summary>
        /// Baileys <c>getUSyncDevices</c>: the devices of the given users from the cache or a usync query (device + LID protocols, message
        /// context). Also learns LID mappings from the response (stored, and PN sessions of newly mapped users move to the LID address)
        /// and persists the <c>device-list</c> key used by session migration. Hosted (Cloud API) devices are not returned.
        /// </summary>
        private async Task<List<JidWithDevice>> GetUSyncDevices(string[] jids, bool useCache, bool ignoreZeroDevices)
        {
            var deviceResults = new List<JidWithDevice>();
            if (!useCache)
            {
                Logger.Debug("not using cache for devices");
            }

            var toFetch = new List<string>();
            foreach (var jid in jids)
            {
                var user = JidDecode(jid).User;
                var normalJid = JidNormalizedUser(jid);

                userDevicesCache.TryGet(user, out var cached);
                var devices = cached as JidWithDevice[];
                if (devices != null && devices.Length > 0 && useCache)
                {
                    deviceResults.AddRange(devices);
                    Logger.Trace(new { user }, "using cache for devices");
                }
                else
                {
                    toFetch.Add(normalJid);
                }
            }

            if (toFetch.Count == 0)
            {
                return deviceResults;
            }

            var query = new USyncQuery().WithContext("message").WithDeviceProtocol().WithLidProtocol();
            foreach (var jid in toFetch)
            {
                query.WithUser(new USyncUser().WithId(jid));
            }

            var result = await ExecuteUSyncQueryAsync(query).ConfigureAwait(false);
            if (result == null)
            {
                return deviceResults;
            }

            // LID mappings that were not known before (their PN sessions are migrated once the device list is stored)
            var newMappings = new List<Events.LidMapping>();
            var lidResults = result.List.Where(x => !string.IsNullOrEmpty(x.Lid)).Select(x => new Events.LidMapping(x.Id, x.Lid!)).ToList();
            if (lidResults.Count > 0)
            {
                Logger.Trace("Storing LID maps from device call");
                try
                {
                    var known = await Repository.LidMapping.GetPnsForLidsAsync(lidResults.Select(x => x.Lid).ToList()).ConfigureAwait(false);
                    var knownLids = new HashSet<string>(known?.Select(x => x.Lid) ?? []);
                    newMappings = lidResults.Where(x => !knownLids.Contains(x.Lid)).ToList();
                    await Repository.LidMapping.StoreLidPnMappingsAsync(lidResults).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warn(new { ex.Message, count = lidResults.Count }, "failed to store LID maps from device call");
                }
            }

            var extracted = ExtractDeviceJids(result.List, Creds.Me.ID, Creds.Me.LID, ignoreZeroDevices);
            var deviceMap = new Dictionary<string, List<JidWithDevice>>();

            foreach (var item in extracted)
            {
                if (!deviceMap.TryGetValue(item.User, out var list))
                {
                    deviceMap[item.User] = list = new List<JidWithDevice>();
                }

                list.Add(item);
                deviceResults.Add(item);
            }

            foreach (var item in deviceMap)
            {
                userDevicesCache.Set(item.Key, item.Value.ToArray());
            }

            try
            {
                var update = new SignalDataSet();
                foreach (var (user, devices) in deviceMap)
                {
                    if (devices.Count > 0)
                    {
                        update.Set(SignalKeyTypes.DeviceList, user, devices.Select(d => (d.Device ?? 0).ToString()).ToArray());
                    }
                }

                if (!update.IsEmpty)
                {
                    await Keys.SetAsync(update).ConfigureAwait(false);
                    Logger.Debug(new { userCount = update.Count }, "stored user device lists for bulk migration");
                }

                foreach (var mapping in newMappings)
                {
                    await Repository.MigrateSessionAsync(mapping.Pn, mapping.Lid).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { ex.Message }, "failed to store user device lists / migrate sessions");
            }

            return deviceResults;
        }

        /// <summary>
        /// Baileys <c>assertSessions</c>: fetches the key bundle of every jid without an open session (or of all with <paramref name="force"/>).
        /// PN jids with a known LID are fetched under their LID, since that is where their session lives.
        /// </summary>
        protected async Task<bool> AssertSessions(List<string> jids, bool force)
        {
            var didFetchNewSession = false;
            var jidsRequiringFetch = new List<string>();
            foreach (var jid in jids.Distinct())
            {
                if (!force && await Repository.ValidateSessionAsync(jid).ConfigureAwait(false))
                {
                    continue;
                }
                jidsRequiringFetch.Add(jid);
            }

            if (jidsRequiringFetch.Count > 0)
            {
                // LID if mapped, otherwise original
                var pnJids = jidsRequiringFetch.Where(j => IsPnUser(j) || IsHostedPnUser(j)).ToList();
                var mapped = pnJids.Count > 0 ? await Repository.LidMapping.GetLidsForPnsAsync(pnJids).ConfigureAwait(false) : null;
                var lidByPn = (mapped ?? []).GroupBy(m => m.Pn).ToDictionary(g => g.Key, g => g.First().Lid);
                var wireJids = jidsRequiringFetch.Select(j => lidByPn.TryGetValue(j, out var lid) ? lid : j).Distinct().ToList();


                Logger.Debug(new { jidsRequiringFetch, wireJids }, "fetching sessions");
                var result = await Query(new BinaryNode()
                {
                    tag = "iq",
                    attrs =
                    {
                        {"xmlns", "encrypt" },
                        {"type", "get" },
                        {"to", S_WHATSAPP_NET }
                    },
                    content = new BinaryNode[]
                    {
                        new BinaryNode()
                        {
                            tag = "key",
                            attrs = { },
                            content = wireJids.Select(x =>
                            {
                                var user = new BinaryNode() { tag = "user", attrs = { { "jid", x } } };
                                if (force) user.attrs["reason"] = "identity";
                                return user;
                            }).ToArray()
                        }
                    }
                });

                await ParseAndInjectE2ESessions(result, Repository);

                didFetchNewSession = true;
            }


            return didFetchNewSession;
        }


        private async Task<MediaUploadResult> WaUploadToServer(MemoryStream stream, MediaUploadOptions options)
        {
            return await MediaMessageUtil.GetWAUploadToServer(SocketConfig, stream, options, RefreshMediaConn);
        }


        public async Task<WebMessageInfo?> SendMessage(string jid, IAnyMessageContent content, IMiscMessageGenerationOptions? options = null)
        {
            var userJid = Creds.Me.ID;

            if (IsJidNewsletter(jid))
            {
                throw new Exception("Cannot send to newsletter, use SendNewsletterMessage instead");
            }

            if (IsJidGroup(jid) && content.DisappearingMessagesInChat.HasValue)
            {
                if (content.DisappearingMessagesInChat == true)
                {
                    await GroupToggleEphemeral(jid, 7 * 24 * 60 * 60);
                }
                else
                {
                    await GroupToggleEphemeral(jid, 0);
                }
                return null;
            }
            else
            {
                var fullMsg = await GenerateWAMessage(jid, content, new MessageGenerationOptions(options)
                {
                    UserJid = userJid,
                    Logger = Logger,
                    Upload = WaUploadToServer
                });

                var deleteModel = content as IDeleteable;
                var editMessage = content as IEditable;
                var additionalAttributes = new Dictionary<string, string>();

                // required for delete
                if (deleteModel?.Delete != null)
                {
                    // if the chat is a group, and I am not the author, then delete the message as an admin
                    if (IsJidGroup(deleteModel.Delete.RemoteJid) && !deleteModel.Delete.FromMe)
                    {
                        additionalAttributes["edit"] = "8";
                    }
                    else
                    {
                        additionalAttributes["edit"] = "7";
                    }
                }
                else if (editMessage?.Edit != null)
                {
                    additionalAttributes["edit"] = "1";
                }


                await RelayMessage(jid, fullMsg.Message, new MessageRelayOptions()
                {
                    MessageID = fullMsg.Key.Id,
                    StatusJidList = options?.StatusJidList,
                    AdditionalAttributes = additionalAttributes,
                });

                fullMsg.MessageTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                await UpsertMessage(fullMsg, MessageEventType.Append);

                return fullMsg;
            }

        }

        public async Task RelayMessage(string jid, Message message, IMessageRelayOptions options)
        {
            var meId = Creds.Me.ID;
            var shouldIncludeDeviceIdentity = false;

            var jidDecoded = JidDecode(jid);
            var user = jidDecoded.User;
            var server = jidDecoded.Server;

            var statusId = "status@broadcast";
            var isNewsletter = server == "newsletter";
            var isGroup = server == "g.us";
            var isStatus = jid == statusId;
            var isLid = server == "lid";

            options.MessageID = options.MessageID ?? GenerateMessageID();

            //options.UseUserDevicesCache = options.UseUserDevicesCache != false;


            var participants = new List<BinaryNode>();
            var destinationJid = (!isStatus) ? JidEncode(user, isLid ? "lid" : isGroup ? "g.us" : isNewsletter ? "newsletter" : "s.whatsapp.net") : statusId;
            var binaryNodeContent = new List<BinaryNode>();
            var devices = new List<JidWithDevice>();

            var meMsg = new Message()
            {
                DeviceSentMessage = new Message.Types.DeviceSentMessage()
                {
                    DestinationJid = destinationJid,
                    Message = message
                }
            };


            if (options.Participant != null)
            {
                // when the retry request is not for a group
                // only send to the specific device that asked for a retry
                // otherwise the message is sent out to every device that should be a recipient
                if (!isGroup && !isStatus)
                {
                    options.AdditionalAttributes["device_fanout"] = "false";
                }

                var participantJidDecoded = JidDecode(options.Participant.Jid);
                devices.Add(new JidWithDevice()
                {
                    Device = participantJidDecoded.Device,
                    User = participantJidDecoded.User,
                });
            }


            // encrypt + sender-key bookkeeping + send happen in one key-store transaction (Baileys relayMessage)
            await Keys.TransactionAsync(async () =>
            {
            var mediaType = GetMediaType(message);
            if (isGroup || isStatus) // Group and Status
            {

                var groupData = await SocketConfig.CachedGroupMetadata(jid, CancellationToken.None);
                if (groupData == null)
                {
                    groupData = await GroupMetaData(jid);
                }


                var senderKeyMap = await Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, jid) ?? new SenderKeyMemory();

                if (options.Participant == null)
                {
                    var participantsList = groupData.Participants.Select(x => x.ID).ToList();

                    if (isStatus && options.StatusJidList?.Count > 0)//TODO
                    {
                        participantsList.AddRange(options.StatusJidList);
                    }


                    var additionalDevices = await GetUSyncDevices(participantsList.ToArray(), options.UseUserDevicesCache ?? false, false);

                    devices.AddRange(additionalDevices);
                }


                var patched = SocketConfig.PatchMessageBeforeSending(message, devices.Select(x => JidEncode(x.User, isLid ? "lid" : "s.whatsapp.net", x.Device)).ToArray());
                var bytes = EncodeWAMessage(patched);//.ToByteArray();

                var encGroup = await Repository.EncryptGroupMessageAsync(destinationJid, meId, bytes);


                List<string> senderKeyJids = new List<string>();
                // ensure a connection is established with every device
                foreach (var item in devices)
                {
                    var deviceJid = JidEncode(item.User, isLid ? "lid" : "s.whatsapp.net", item.Device);
                    if (!senderKeyMap.ContainsKey(deviceJid) || options.Participant != null)
                    {
                        senderKeyJids.Add(deviceJid);
                        // store that this person has had the sender keys sent to them
                        senderKeyMap[deviceJid] = true;
                    }
                }

                // if there are some participants with whom the session has not been established
                // if there are, we re-send the senderkey
                if (senderKeyJids.Count > 0)
                {
                    var senderKeyMsg = new Message()
                    {
                        SenderKeyDistributionMessage = new Message.Types.SenderKeyDistributionMessage()
                        {
                            AxolotlSenderKeyDistributionMessage = encGroup.SenderKeyDistributionMessage.ToByteString(),
                            GroupId = jid
                        }
                    };

                    await AssertSessions(senderKeyJids, false);

                    Dictionary<string, string> mediaTypeAttr = new Dictionary<string, string>()
                {
                    {"mediatype",mediaType }
                };
                    var result = await CreateParticipantNodesAsync(senderKeyJids.ToArray(), senderKeyMsg, mediaType != null ? mediaTypeAttr : null);
                    shouldIncludeDeviceIdentity = shouldIncludeDeviceIdentity || result.ShouldIncludeDeviceIdentity;

                    participants.AddRange(result.Nodes);
                }


                binaryNodeContent.Add(new BinaryNode()
                {
                    tag = "enc",
                    attrs =
                    {
                        {"v","2" },
                        {"type","skmsg" },

                    },
                    content = encGroup.CipherText

                });

                await Keys.SetOneAsync(SignalKeyTypes.SenderKeyMemory, jid, senderKeyMap);
            }
            else if (isNewsletter)
            {
                var patched = SocketConfig.PatchMessageBeforeSending(message, []);
                var bytes = EncodeNewsletterMessage(patched);
                binaryNodeContent.Add(new BinaryNode()
                {
                    tag = "plaintext",
                    content = bytes
                });
            }
            else
            {
                var me = JidDecode(meId);
                var meUser = me.User;
                var meDevice = me.Device;

                if (options.Participant == null)
                {
                    //options.Participant = new MessageParticipant()
                    //{
                    //    Count = 0,
                    //    Jid = jid
                    //};
                    devices.Add(new JidWithDevice() { User = user });
                    // do not send message to self if the device is 0 (mobile)
                    if (meDevice != null && meDevice != 0)
                    {
                        devices.Add(new JidWithDevice() { User = meUser });
                    }
                    var additionalDevices = await GetUSyncDevices([meId, jid], options.UseUserDevicesCache ?? false, true);
                    devices.AddRange(additionalDevices);
                }

                List<string> allJids = new List<string>();
                List<string> meJids = new List<string>();
                List<string> otherJids = new List<string>();
                foreach (var item in devices)
                {
                    var iuser = item.User;
                    var idevice = item.Device;
                    var isMe = iuser == meUser;
                    var addJid = JidEncode((isMe && isLid) ? Creds.Me.LID.Split(":")[0] ?? iuser : iuser, isLid ? "lid" : "s.whatsapp.net", idevice);
                    if (isMe)
                    {
                        meJids.Add(addJid);
                    }
                    else
                    {
                        otherJids.Add(addJid);
                    }
                    allJids.Add(addJid);
                }

                await AssertSessions(allJids, false);

                Dictionary<string, string> mediaTypeAttr = new Dictionary<string, string>()
                {
                    {"mediatype",mediaType }
                };


                //TODO Add Media Type
                var meNode = await CreateParticipantNodesAsync(meJids.ToArray(), meMsg, mediaType != null ? mediaTypeAttr : null);
                var otherNode = await CreateParticipantNodesAsync(otherJids.ToArray(), message, mediaType != null ? mediaTypeAttr : null);

                participants.AddRange(meNode.Nodes);
                participants.AddRange(otherNode.Nodes);
                shouldIncludeDeviceIdentity = shouldIncludeDeviceIdentity || meNode.ShouldIncludeDeviceIdentity || otherNode.ShouldIncludeDeviceIdentity;

            }

            if (participants.Count > 0)
            {
                binaryNodeContent.Add(new BinaryNode()
                {
                    tag = "participants",
                    attrs = { },
                    content = participants.ToArray()
                });
            }

            var stanza = new BinaryNode()
            {
                tag = "message",
                attrs = {
                        {"id", options.MessageID  },
                        {"type" , "text" }
                }
            };

            if (options.AdditionalAttributes != null)
            {
                foreach (var item in options.AdditionalAttributes)
                {
                    stanza.attrs.Add(item.Key, item.Value);
                }
            }

            // if the participant to send to is explicitly specified (generally retry recp)
            // ensure the message is only sent to that person
            // if a retry receipt is sent to everyone -- it'll fail decryption for everyone else who received the msg
            if (options.Participant != null)
            {
                if (IsJidGroup(destinationJid))
                {
                    stanza.attrs["to"] = destinationJid;
                    stanza.attrs["participant"] = options.Participant.Jid;
                }
                else if (AreJidsSameUser(options.Participant.Jid, meId))
                {
                    stanza.attrs["to"] = options.Participant.Jid;
                    stanza.attrs["participant"] = destinationJid;
                }
                else
                {
                    stanza.attrs["to"] = options.Participant.Jid;
                }
            }
            else
            {
                stanza.attrs["to"] = destinationJid;
            }

            if (shouldIncludeDeviceIdentity)
            {
                binaryNodeContent.Add(new BinaryNode()
                {
                    tag = "device-identity",
                    attrs = { },
                    content = EncodeSignedDeviceIdentity(Creds.Account, true)
                });
            }

            stanza.content = binaryNodeContent.ToArray();

            //TODO: Button Type

            Logger.Debug(new { msgId = options.MessageID }, $"sending message to ${participants.Count} devices");

            await SendNodeAsync(stanza).ConfigureAwait(false);

            // Baileys: cache the sent message so a retry receipt can be answered without getMessage (not for single-device resends)
            if (SocketConfig.EnableRecentMessageCache && options.Participant == null)
            {
                RetryManager.AddRecentMessage(destinationJid, options.MessageID, message);
            }
            }, meId);
        }

        private byte[] EncodeNewsletterMessage(Message patched)
        {
            return patched.ToByteArray();
        }

        public async Task<ParticipantNode> CreateParticipantNodesAsync(string[] jids, Message message, Dictionary<string, string>? attrs)
        {
            ParticipantNode result = new ParticipantNode();
            var patched = SocketConfig.PatchMessageBeforeSending(message, jids);
            var bytes = EncodeWAMessage(patched);//.ToByteArray();

            result.ShouldIncludeDeviceIdentity = false;
            List<BinaryNode> nodes = new List<BinaryNode>();

            foreach (var jid in jids)
            {
                var enc = await Repository.EncryptMessageAsync(jid, bytes);
                if (enc.Type == "pkmsg")
                {
                    result.ShouldIncludeDeviceIdentity = true;
                }
                var encNode = new BinaryNode()
                {
                    tag = "enc",
                    attrs =
                            {
                                {"v","2" },
                                {"type",enc.Type },
                            },
                    content = enc.CipherText
                };
                if (attrs != null)
                {
                    foreach (var attr in attrs)
                    {
                        encNode.attrs[attr.Key] = attr.Value;
                    }
                }
                var node = new BinaryNode()
                {
                    tag = "to",
                    attrs = { { "jid", jid } },
                    content = new BinaryNode[]
                    {
                        encNode
                    }
                };
                nodes.Add(node);
            }

            result.Nodes = nodes.ToArray();

            return result;
        }

        public string GetMediaType(Message message)
        {
            if (message.ImageMessage != null)
            {
                return "image";
            }
            else if (message.VideoMessage != null)
            {
                return message.VideoMessage.GifPlayback ? "gif" : "video";
            }
            else if (message.AudioMessage != null)
            {
                return message.AudioMessage.Ptt ? "ptt" : "audio";
            }
            else if (message.ContactMessage != null)
            {
                return "vcard";
            }
            else if (message.DocumentMessage != null)
            {
                return "document";
            }
            else if (message.ContactsArrayMessage != null)
            {
                return "contact_array";
            }
            else if (message.LiveLocationMessage != null)
            {
                return "livelocation";
            }
            else if (message.StickerMessage != null)
            {
                return "sticker";
            }
            else if (message.ListMessage != null)
            {
                return "list";
            }
            else if (message.ListResponseMessage != null)
            {
                return "list_response";
            }
            else if (message.ButtonsResponseMessage != null)
            {
                return "buttons_response";
            }
            else if (message.OrderMessage != null)
            {
                return "order";
            }
            else if (message.ProductMessage != null)
            {
                return "product";
            }
            else if (message.InteractiveResponseMessage != null)
            {
                return "native_flow_response";
            }
            else
            {
                return null; // Or handle any other cases accordingly
            }
        }

        public async Task<MediaConnInfo> RefreshMediaConn(bool refresh = false)
        {
            if (CurrentMedia == null)
            {
                refresh = true;
            }
            else
            {
                DateTime currentTime = DateTime.Now;
                DateTime fetchDateTime = CurrentMedia.FetchDate;
                var ttlInSeconds = CurrentMedia.Ttl;
                TimeSpan timeDifference = currentTime - fetchDateTime;
                double millisecondsDifference = timeDifference.TotalMilliseconds;
                if (millisecondsDifference > ttlInSeconds * 1000)
                {
                    refresh = true;
                }
            }

            if (refresh)
            {
                var result = await Query(new BinaryNode()
                {
                    tag = "iq",
                    attrs =
                    {
                        { "type","set" },
                        { "xmlns", "w:m" },
                        {"to" , S_WHATSAPP_NET }
                    },
                    content = new BinaryNode[]
                    {
                    new BinaryNode()
                    {
                        tag = "media_conn",
                        attrs = {}
                    }
                    }
                });

                var mediaConnNode = GetBinaryNodeChild(result, "media_conn");
                var hostNodes = GetBinaryNodeChildren(mediaConnNode, "host");
                CurrentMedia = new MediaConnInfo()
                {
                    Auth = mediaConnNode.getattr("auth") ?? "",
                    Ttl = mediaConnNode.getattr("ttl")?.ToUInt64(),
                    FetchDate = DateTime.Now,
                    Hosts = hostNodes.Select(x => new MediaHost
                    {
                        HostName = x.getattr("hostname") ?? "",
                        MaxContentLengthBytes = x.getattr("maxContentLengthBytes").ToUInt32(),
                    }).ToArray()
                };
                Logger.Debug("fetched media connection");
            }

            return CurrentMedia;
        }
    }
}
