using Proto;
using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Types.Sending.NonMedia;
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
using System.Security.Cryptography;
using Google.Protobuf;
using BaileysCSharp.Core.Signal.LibSignal;
using Org.BouncyCastle.Asn1.X509;

namespace BaileysCSharp.Core.Socket
{

    public abstract class MessagesSendSocket : NewsletterSocket
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                RetryManager.Dispose();
                if (SocketConfig.UserDevicesCache == null)
                {
                    UserDevices.Dispose(); // an injected cache belongs to the application
                }
            }
        }

        /// <summary>usync device lists (Baileys <c>userDevicesCache</c> + <c>devicesMutex</c>, 5 min TTL), also updated by device notifications.</summary>
        protected internal UserDevicesCache UserDevices { get; }

        /// <summary>Baileys <c>pendingMessageAcks</c>: stanzas waiting for their <c>ack class="message"</c>, completed by the receive side.</summary>
        internal PendingMessageAcks PendingAcks { get; } = new();

        /// <summary>Baileys <c>newsletterServerIds</c>: <c>server_id</c> of newsletter messages, learned from their acks.</summary>
        internal NewsletterServerIdCache NewsletterServerIds { get; } = new();

        // tctoken storage ids with an issuance in flight (Baileys inFlightTcTokenIssuance), so rapid sends do not issue twice
        private readonly HashSet<string> inFlightTcTokenIssuance = new(StringComparer.Ordinal);

        /// <summary>Retry counters and the recent-sent-messages cache (Baileys <c>messageRetryManager</c>).</summary>
        protected MessageRetryManager RetryManager { get; }

        public MessagesSendSocket([NotNull] SocketConfig config) : base(config)
        {
            RetryManager = new MessageRetryManager(config.Logger, config.MaxMsgRetryCount, config.TimeProvider, counterCache: config.MsgRetryCounterCache);
            UserDevices = config.UserDevicesCache ?? new UserDevicesCache(config.TimeProvider, config.Logger);
        }

        /// <summary>The <c>receipt</c> stanza of Baileys <c>sendReceipt</c>: <paramref name="timestamp"/> (unix seconds) is added for read receipts; <paramref name="receiptClass"/> (<c>status</c>) sets the class.</summary>
        internal static BinaryNode BuildReceiptNode(string jid, string? participant, IReadOnlyList<string> messageIds, string type, long timestamp, string? receiptClass = null)
        {
            if (messageIds == null || messageIds.Count == 0)
            {
                throw new Boom("missing ids in receipt");
            }

            var node = new BinaryNode("receipt");
            node.attrs["id"] = messageIds[0];

            // class="status" marks the receipt of a status publication (Baileys receiptClass)
            if (!string.IsNullOrEmpty(receiptClass))
            {
                node.attrs["class"] = receiptClass;
            }

            if (type == MessageReceiptType.Read || type == MessageReceiptType.ReadSelf)
            {
                node.attrs["t"] = timestamp.ToString();
            }

            if (type == MessageReceiptType.Sender && (IsPnUser(jid) || IsLidUser(jid)))
            {
                node.attrs["recipient"] = jid;
                node.attrs["to"] = participant!;
            }
            else
            {
                node.attrs["to"] = jid;
                if (!string.IsNullOrEmpty(participant))
                {
                    node.attrs["participant"] = participant;
                }
            }

            if (!string.IsNullOrEmpty(type))
            {
                node.attrs["type"] = type;
            }

            if (messageIds.Count > 1)
            {
                node.content = new BinaryNode("list")
                {
                    content = messageIds.Skip(1).Select(id =>
                    {
                        var item = new BinaryNode("item");
                        item.attrs["id"] = id;
                        return item;
                    }).ToArray()
                };
            }

            return node;
        }

        /// <summary>Baileys <c>sendReceipt</c>: generic receipt (delivery, read, played, ...).</summary>
        public async Task SendReceipt(string jid, string? participant, IReadOnlyList<string> messageIds, string type, string? receiptClass = null)
        {
            var node = BuildReceiptNode(jid, participant, messageIds, type, SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds(), receiptClass);
            Logger.Debug(new { node.attrs, messageIds }, "sending receipt for messages");
            await SendNodeAsync(node).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>aggregateMessageKeysNotFromMe</c>: keys not sent by us grouped by chat and participant.</summary>
        internal static List<(string Jid, string? Participant, List<string> MessageIds)> AggregateMessageKeysNotFromMe(IEnumerable<MessageKey> keys)
        {
            var map = new Dictionary<string, (string Jid, string? Participant, List<string> MessageIds)>();
            foreach (var key in keys)
            {
                if (key.FromMe) continue;
                var uqKey = $"{key.RemoteJid}:{(string.IsNullOrEmpty(key.Participant) ? "" : key.Participant)}";
                if (!map.TryGetValue(uqKey, out var group))
                {
                    group = (key.RemoteJid, string.IsNullOrEmpty(key.Participant) ? null : key.Participant, new List<string>());
                    map[uqKey] = group;
                }
                group.MessageIds.Add(key.Id);
            }
            return map.Values.ToList();
        }

        /// <summary>Baileys <c>sendReceipts</c>: bulk receipts for keys of different chats and participants (own messages are skipped).</summary>
        public async Task SendReceipts(IEnumerable<MessageKey> keys, string type)
        {
            foreach (var (jid, participant, messageIds) in AggregateMessageKeysNotFromMe(keys))
            {
                await SendReceipt(jid, participant, messageIds, type).ConfigureAwait(false);
            }
        }

        /// <summary>The receipt type for reading: <c>read</c> when the readreceipts privacy is <c>all</c>, else <c>read-self</c>.</summary>
        internal static string ReadReceiptType(IReadOnlyDictionary<string, string>? privacySettings)
            => privacySettings != null && privacySettings.TryGetValue("readreceipts", out var value) && value == "all"
                ? MessageReceiptType.Read
                : MessageReceiptType.ReadSelf;

        /// <summary>Baileys <c>readMessages</c>: marks messages as read; the receipt type follows the (cached) readreceipts privacy setting.</summary>
        public async Task ReadMessages(IEnumerable<MessageKey> keys)
        {
            var privacySettings = await FetchPrivacySettings().ConfigureAwait(false);
            await SendReceipts(keys, ReadReceiptType(privacySettings)).ConfigureAwait(false);
        }

        /// <summary>The wire jid of a device: its own jid when known, else user and device on the server of the conversation.</summary>
        internal static string DeviceJid(JidWithDevice device, bool isLid)
            => device is DeviceWithJid { Jid.Length: > 0 } withJid
                ? withJid.Jid
                : JidEncode(device.User, isLid ? "lid" : "s.whatsapp.net", device.Device);

        /// <summary>
        /// Baileys <c>getUSyncDevices</c>: the devices of the given users from the cache (5 minute TTL, kept current by device notifications)
        /// or a usync query (device + LID protocols, message context). Jids that already name a device are returned as is. Also learns LID
        /// mappings from the response (stored, and PN sessions of newly mapped users move to the LID address) and persists the
        /// <c>device-list</c> key used by session migration. Devices of users requested by LID carry LID jids. Hosted (Cloud API) devices
        /// are not returned.
        /// </summary>
        internal async Task<List<DeviceWithJid>> GetUSyncDevices(string[] jids, bool useCache, bool ignoreZeroDevices)
        {
            var deviceResults = new List<DeviceWithJid>();
            if (!useCache)
            {
                Logger.Debug("not using cache for devices");
            }

            var toFetch = new List<string>();
            foreach (var jid in jids)
            {
                var decoded = JidDecode(jid);
                var user = decoded?.User;
                if (decoded?.Device != null && !string.IsNullOrEmpty(user))
                {
                    // explicit device: nothing to look up
                    deviceResults.Add(DeviceWithJid.From(decoded));
                    continue;
                }

                if (string.IsNullOrEmpty(user)) continue;

                if (useCache && UserDevices.TryGet(user, out var cached))
                {
                    deviceResults.AddRange(cached.Select(d => DeviceWithJid.From(d)));
                    Logger.Trace(new { user }, "using cache for devices");
                }
                else
                {
                    toFetch.Add(JidNormalizedUser(jid));
                }
            }

            if (toFetch.Count == 0)
            {
                return deviceResults;
            }

            var requestedLidUsers = new HashSet<string>();
            foreach (var jid in toFetch)
            {
                if (IsLidUser(jid) || IsHostedLidUser(jid))
                {
                    var user = JidDecode(jid)?.User;
                    if (user != null) requestedLidUsers.Add(user);
                }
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
            var deviceMap = new Dictionary<string, List<FullJid>>();

            foreach (var item in extracted)
            {
                if (!deviceMap.TryGetValue(item.User, out var list))
                {
                    deviceMap[item.User] = list = new List<FullJid>();
                }

                list.Add(item);
            }

            // process each user's devices as a group; users requested by LID keep the LID server
            foreach (var (user, userDevices) in deviceMap)
            {
                var isLidUser = requestedLidUsers.Contains(user);
                foreach (var item in userDevices)
                {
                    deviceResults.Add(DeviceWithJid.From(item, isLidUser ? item.Server : null));
                }
            }

            await UserDevices.SetManyAsync(deviceMap.Select(x => new KeyValuePair<string, FullJid[]>(x.Key, x.Value.ToArray()))).ConfigureAwait(false);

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


        /// <summary>
        /// Fetches the missing sessions before a fan-out without failing the send when WhatsApp refuses the keys of some devices (a removed
        /// companion still in the device cache gets an <c>error</c> in its <c>user</c>; #3089). Like WAWebSendMsgCreateFanoutStanza, which logs a failed
        /// ensureE2ESessions and goes on, devices left without a session fail to encrypt and are dropped from the fan-out. Returns the fetch error,
        /// so a send that then reaches no device fails with it.
        /// </summary>
        private async Task<Exception?> AssertSessionsForSend(List<string> jids)
        {
            try
            {
                await AssertSessions(jids, false).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { ex.Message, count = jids.Count }, "could not fetch every session, sending to the devices that have one");
                return ex;
            }
        }

        /// <summary>Runs a fan-out encryption; when it fails after a session fetch error, the fetch error is the more telling cause.</summary>
        private static async Task<T> EncryptOrThrowSessionError<T>(Exception? sessionError, Func<Task<T>> encrypt)
        {
            try
            {
                return await encrypt().ConfigureAwait(false);
            }
            catch (Exception ex) when (sessionError != null && ex is not OperationCanceledException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(sessionError).Throw();
                throw;
            }
        }

        protected virtual async Task<MediaUploadResult> WaUploadToServer(Stream stream, MediaUploadOptions options)
        {
            return await MediaMessageUtil.GetWAUploadToServer(SocketConfig, stream, options, RefreshMediaConn);
        }

        /// <summary>Baileys <c>getUrlInfo</c> option of <c>sendMessage</c>: link preview fetcher configured from <see cref="SocketConfig"/>, or null when disabled.</summary>
        private Func<string, Task<WAUrlInfo?>>? BuildGetUrlInfo()
        {
            if (!SocketConfig.GenerateLinkPreview)
            {
                return null;
            }

            return text => LinkPreviewUtil.GetUrlInfoAsync(text, new LinkPreviewOptions
            {
                ThumbnailWidth = SocketConfig.LinkPreviewImageThumbnailWidth,
                FetchTimeoutMs = SocketConfig.LinkPreviewFetchTimeoutMs,
                Logger = Logger,
                UploadImage = SocketConfig.GenerateHighQualityLinkPreview ? WaUploadToServer : null,
            });
        }

        /// <summary>
        /// Sends a message to a newsletter (channel): text, media (uploaded unencrypted, no media key), a poll, an edit of a text post or a delete.
        /// Baileys' <c>sendMessage</c> relays newsletter messages in the same path; C# keeps a separate entry point (<see cref="SendMessage"/> rejects
        /// newsletter jids). A post returns its message (its <c>Key.ServerId</c> is set when the ack was awaited, see
        /// <see cref="NewsletterSendOptions.AwaitServerAck"/>); an edit or delete waits for the ack (<see cref="Boom"/> 408 when none comes,
        /// "Server rejected the message" when the ack carries an error) and returns the protocol message.
        /// </summary>
        public async Task<WebMessageInfo?> SendNewsletterMessage(string jid, INewsletterMessageContent content, NewsletterSendOptions? options = null)
        {
            var decoded = JidUtils.JidDecode(jid);
            if (decoded?.Server != "newsletter")
            {
                throw new Exception($"{decoded?.Server} not supported");
            }

            options ??= new NewsletterSendOptions();

            // checked before anything is uploaded; a child waits for the ack of its parent
            var association = content is NewsletterMediaMessage associable ? MessageAssociationUtil.ResolveNewsletter(associable, jid) : null;
            if (association != null && MessageAssociationUtil.WaitsForParentAck(association))
            {
                await WaitForParentAck(association, jid).ConfigureAwait(false);
            }

            var mutation = NewsletterMutation.None;
            var relayId = options.MessageId ?? GenerateMessageID();
            Message payload;
            Message relayMessage;
            switch (content)
            {
                case NewsletterTextMessage text:
                    payload = relayMessage = new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = text.Text } };
                    break;
                case NewsletterMediaMessage media:
                    payload = relayMessage = await NewsletterMessageUtil.PrepareMediaAsync(media, WaUploadToServer, options.MediaUploadTimeoutMs, Logger).ConfigureAwait(false);
                    break;
                case NewsletterPollMessage poll:
                    payload = relayMessage = NewsletterMessageUtil.BuildPoll(poll);
                    break;
                case NewsletterEditMessage edit:
                {
                    ValidateNewsletterMutation(jid, edit.Key, revoke: false);
                    var edited = new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = edit.Text } };
                    payload = new Message
                    {
                        ProtocolMessage = new Message.Types.ProtocolMessage
                        {
                            Key = edit.Key,
                            Type = Message.Types.ProtocolMessage.Types.Type.MessageEdit,
                            EditedMessage = edited,
                            TimestampMs = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                        },
                    };
                    // the channel RPC addresses the original client id and carries the edited payload directly
                    relayMessage = edited;
                    relayId = edit.Key.Id;
                    mutation = NewsletterMutation.Edit;
                    break;
                }
                case NewsletterRevokeMessage revoke:
                    ValidateNewsletterMutation(jid, revoke.Key, revoke: true);
                    payload = new Message { ProtocolMessage = new Message.Types.ProtocolMessage { Key = revoke.Key, Type = Message.Types.ProtocolMessage.Types.Type.Revoke } };
                    relayMessage = new Message();
                    relayId = revoke.Key.Id;
                    mutation = NewsletterMutation.Revoke;
                    break;
                default:
                    throw new Boom($"Unsupported newsletter content {content?.GetType().Name}", new BoomData(400));
            }

            var fullMsg = new WebMessageInfo()
            {
                Message = payload,
                MessageTimestamp = (ulong)SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds(),
                Status = WebMessageInfo.Types.Status.Pending,
                Key = new MessageKey()
                {
                    FromMe = true,
                    RemoteJid = jid,
                    Participant = Creds.Me.ID,
                    // an edit or delete is its own message; the relay uses the id of the post
                    Id = mutation == NewsletterMutation.None ? relayId : GenerateMessageID()
                }
            };

            if (association != null)
            {
                MessageAssociationUtil.Associate(fullMsg, association.Type, association.ParentKey, false, jid);
                relayMessage = fullMsg.Message;
            }

            await RelayMessage(jid, relayMessage, new MessageRelayOptions()
            {
                MessageID = relayId,
                NewsletterSubscriberOnly = options.SubscriberOnly,
                NewsletterMutation = mutation,
                NewsletterMessage = mutation == NewsletterMutation.None ? fullMsg : null,
                AwaitServerAck = options.AwaitServerAck,
            }).ConfigureAwait(false);

            if (SocketConfig.EmitOwnEvents)
            {
                await UpsertMessage(fullMsg, MessageEventType.Append);
            }
            return fullMsg;
        }

        /// <summary>The checks Baileys <c>sendMessage</c> makes before a channel edit or delete: the key names this channel and the original id; a delete needs the server id.</summary>
        private void ValidateNewsletterMutation(string jid, MessageKey key, bool revoke)
        {
            if (!string.IsNullOrEmpty(key.RemoteJid) && JidNormalizedUser(key.RemoteJid) != JidNormalizedUser(jid))
            {
                throw new Boom("Channel mutation key must match the destination channel", new BoomData(400));
            }

            if (string.IsNullOrEmpty(key.Id))
            {
                throw new Boom("Channel edits and deletes require the original message ID", new BoomData(400));
            }

            if (revoke && string.IsNullOrEmpty(key.ServerId) && NewsletterServerIds.Get(PendingMessageAcks.Key(jid, key.Id)) == null)
            {
                throw new Boom("Channel deletes require the original server ID (server_id). Wait for the ACK or use the key from messages.update.", new BoomData(400));
            }
        }

        /// <summary>The media payload of a channel message (what an upload handle is registered for).</summary>
        private static object? NewsletterMediaPayload(Message m)
            => (object?)m.ImageMessage ?? (object?)m.VideoMessage ?? (object?)m.PtvMessage ?? (object?)m.AudioMessage ?? (object?)m.DocumentMessage ?? m.StickerMessage;

        /// <summary>
        /// Baileys <c>relayMessage</c> newsletter branch: the unencrypted message in a <c>&lt;plaintext&gt;</c> node, no sessions or devices. An edit or
        /// delete (and a post with <see cref="IMessageRelayOptions.AwaitServerAck"/>) waits for the ack and puts the <c>server_id</c> on
        /// <see cref="IMessageRelayOptions.NewsletterMessage"/>.
        /// </summary>
        private async Task RelayNewsletterMessage(string jid, Message message, IMessageRelayOptions options)
        {
            var mutation = options.NewsletterMutation;
            var originalPayload = NewsletterMediaPayload(NormalizeMessageContent(message) ?? message);
            var patched = mutation == NewsletterMutation.Revoke ? new Message() : SocketConfig.PatchMessageBeforeSending(message, []);
            var normalized = NormalizeMessageContent(patched) ?? patched;
            var mediaType = mutation == NewsletterMutation.Edit && !string.IsNullOrWhiteSpace(normalized.ExtendedTextMessage?.MatchedText)
                ? "url"
                : normalized.PtvMessage != null ? "ptv" : GetMediaType(normalized);

            // a hook can clone a media payload or replace its upload in place, so the handle is used only while the sent payload still points at its upload
            var payload = NewsletterMediaPayload(normalized);
            var entry = NewsletterMediaHandles.Get(payload) ?? NewsletterMediaHandles.Get(originalPayload);
            var handle = entry != null && payload != null && NewsletterMediaHandles.IsSameUpload(entry, payload) ? entry.Handle : null;

            var stanza = NewsletterMessageUtil.BuildStanza(jid, options.MessageID, patched, mutation, options.NewsletterSubscriberOnly, mediaType, handle, options.AdditionalAttributes, MessageStanzaUtil.GetMessageType(patched));

            Logger.Debug(new { msgId = options.MessageID }, $"sending newsletter message to {jid}");
            var trackParentAck = mutation == NewsletterMutation.None && !(options.AdditionalAttributes?.ContainsKey("edit") ?? false);
            var serverId = await SendWithAckTracking(stanza, mutation != NewsletterMutation.None, trackParentAck, options.AwaitServerAck).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(serverId) && options.NewsletterMessage != null)
            {
                options.NewsletterMessage.Key.ServerId = serverId;
                options.NewsletterMessage.Status = WebMessageInfo.Types.Status.ServerAck;
            }
        }

        private static Boom AckTimedOut(bool newsletter)
            => new(newsletter ? "Timed out waiting for a channel acknowledgement" : "Timed out waiting for a message acknowledgement", new BoomData(DisconnectReason.TimedOut));

        /// <summary>
        /// Baileys <c>waitForAck</c>: waits (<see cref="SocketConfig.DefaultQueryTimeoutMs"/>, none when 0) for the pending ack. A timeout is a
        /// <see cref="Boom"/> 408, a closed connection its error, an ack with an <c>error</c> "Server rejected the message".
        /// </summary>
        private async Task WaitForAck(PendingMessageAck entry, bool newsletter)
        {
            var timeout = SocketConfig.DefaultQueryTimeoutMs;
            if (timeout <= 0)
            {
                // nothing bounds the wait: the retention must not end it either
                entry.CancelExpiry?.Invoke();
            }

            // retention does not end the entry while someone is waiting for its ack (a child waits on its parent)
            entry.AddWaiter();
            PendingAckResult result;
            try
            {
                result = timeout > 0
                    ? await entry.Result.WaitAsync(TimeSpan.FromMilliseconds(timeout), SocketConfig.TimeProvider).ConfigureAwait(false)
                    : await entry.Result.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw AckTimedOut(newsletter);
            }
            finally
            {
                entry.RemoveWaiter();
            }

            if (result.Error != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.Error).Throw();
            }

            if (result.Ack == null)
            {
                throw AckTimedOut(newsletter);
            }

            AssertNodeErrorFree(result.Ack);
            var error = result.Ack.getattr("error");
            if (!string.IsNullOrEmpty(error))
            {
                throw new Boom("Server rejected the message", new BoomData(int.TryParse(error, out var code) && code != 0 ? code : 502));
            }
        }

        /// <summary>
        /// Baileys <c>sendWithAckTracking</c>: registers the pending ack (by chat and id) before the stanza goes out so the ack cannot be missed. An edit
        /// or delete (<paramref name="mutation"/>), or any send with <paramref name="awaitAck"/>, waits for the ack; a post only lets the receive side
        /// complete it. Returns the <c>server_id</c> of the ack when it was already there. The entry ends with its ack, the closed connection or after
        /// twice the query timeout (not at all while <paramref name="trackParentAck"/> and the timeout is 0).
        /// </summary>
        private async Task<string?> SendWithAckTracking(BinaryNode stanza, bool mutation, bool trackParentAck, bool awaitAck = false)
        {
            // both channels and caller supplied message ids can reuse an id across destinations
            var jid = stanza.attrs["to"];
            var key = PendingMessageAcks.Key(jid, stanza.attrs["id"]);
            var isNewsletter = JidUtils.IsJidNewsletter(jid);
            if (mutation && PendingAcks.TryGet(key, out var parent) && !parent.Mutation)
            {
                // the edit or delete follows the ack of the post it targets
                await WaitForAck(parent, isNewsletter).ConfigureAwait(false);
            }

            var entry = PendingAcks.TryGet(key, out _) ? null : PendingAcks.Register(key, mutation);
            if (entry == null)
            {
                if (!isNewsletter)
                {
                    await SendNodeAsync(stanza).ConfigureAwait(false);
                    return null;
                }

                throw new Boom("A channel operation is already awaiting acknowledgement for this message", new BoomData(409));
            }

            if (isNewsletter && !mutation)
            {
                NewsletterServerIds.Delete(key);
            }

            if (!(trackParentAck && SocketConfig.DefaultQueryTimeoutMs <= 0))
            {
                StartAckExpiry(entry, TimeSpan.FromMilliseconds(2 * (SocketConfig.DefaultQueryTimeoutMs > 0 ? SocketConfig.DefaultQueryTimeoutMs : 60_000)));
            }

            try
            {
                var sending = SendNodeAsync(stanza);
                if (mutation || awaitAck)
                {
                    var waiting = WaitForAck(entry, isNewsletter);
                    try
                    {
                        await sending.ConfigureAwait(false);
                    }
                    catch
                    {
                        // the wait ends with the entry; its outcome is not wanted any more
                        _ = waiting.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw;
                    }
                    await waiting.ConfigureAwait(false);
                }
                else
                {
                    await sending.ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // an edit or delete that timed out keeps its entry, so a late ack does not look like the ack of a post
                var retainMutation = mutation && ex is Boom { Data.StatusCode: (int)DisconnectReason.TimedOut };
                if (!retainMutation)
                {
                    entry.Finish();
                }

                throw;
            }

            // only the ack captured by this send, even if the id has been reused since
            if (entry.Result.IsCompletedSuccessfully && entry.Result.Result is { Ack: { } ack, Error: null }
                && string.IsNullOrEmpty(ack.getattr("error")) && GetBinaryNodeChild(ack, "error") == null)
            {
                return ack.getattr("server_id");
            }

            return null;
        }

        /// <summary>Ends a pending ack as timed out once <paramref name="retention"/> passed without its ack (Baileys <c>ackRetention</c>).</summary>
        private void StartAckExpiry(PendingMessageAck entry, TimeSpan retention)
        {
            var cts = new CancellationTokenSource();
            entry.CancelExpiry = () => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };
            _ = entry.Result.ContinueWith(_ => { cts.Cancel(); cts.Dispose(); }, TaskScheduler.Default);
            _ = Task.Delay(retention, SocketConfig.TimeProvider, cts.Token).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) entry.Expire();
            }, TaskScheduler.Default);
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
                if (options?.GroupStatus == true && !IsJidGroup(jid))
                {
                    throw new Boom("Group statuses can only be sent to a group", new BoomData(400));
                }

                var statusMentions = ValidateStatusMentions(jid, options?.StatusMentions);
                var association = MessageAssociationUtil.Resolve(content, jid);

                // album children have always been sent without waiting for the album's acknowledgement
                if (association != null && MessageAssociationUtil.WaitsForParentAck(association))
                {
                    await WaitForParentAck(association, jid).ConfigureAwait(false);
                }

                var fullMsg = await GenerateWAMessage(jid, content, new MessageGenerationOptions(options)
                {
                    UserJid = userJid,
                    Logger = Logger,
                    Upload = WaUploadToServer,
                    GetUrlInfo = BuildGetUrlInfo()
                });
                // an album parent key is written by the content generation; an association is written here
                if (association is { IsAlbumParentKey: false })
                {
                    MessageAssociationUtil.Associate(fullMsg, association.Type, association.ParentKey, false, jid);
                }

                var deleteModel = content as IDeleteable;
                var editMessage = content as IEditable;
                var additionalAttributes = new Dictionary<string, string>();
                var additionalNodes = new List<BinaryNode>();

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
                else if (content is PollMessageContent)
                {
                    additionalNodes.Add(new BinaryNode("meta") { attrs = { ["polltype"] = "creation" } });
                }


                // buttons, list and interactive messages need a <biz> node or receivers drop them (Baileys getBizNodeForMessage)
                if (InteractiveMessageUtil.GetBizNodeForMessage(fullMsg.Message) is { } bizNode)
                {
                    additionalNodes.Add(bizNode);
                }

                if (statusMentions.Count > 0)
                {
                    // WASmaxStatusPublishPostBroadcastStatusRPC: <meta><mentioned_users><to jid/>...</mentioned_users></meta>
                    additionalNodes.Add(new BinaryNode("meta")
                    {
                        content = new[] { new BinaryNode("mentioned_users") { content = statusMentions.Select(target => new BinaryNode("to") { attrs = { ["jid"] = target } }).ToArray() } },
                    });
                }

                await RelayMessage(jid, fullMsg.Message, new MessageRelayOptions()
                {
                    MessageID = fullMsg.Key.Id,
                    StatusJidList = options?.StatusJidList,
                    AdditionalAttributes = additionalAttributes,
                    AdditionalNodes = additionalNodes,
                    GroupStatus = options?.GroupStatus == true,
                });

                fullMsg.MessageTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (SocketConfig.EmitOwnEvents)
                {
                    await UpsertMessage(fullMsg, MessageEventType.Append);
                }

                if (statusMentions.Count > 0)
                {
                    await SendStatusMentionNotices(fullMsg.Key, statusMentions).ConfigureAwait(false);
                }

                return fullMsg;
            }

        }

        /// <summary>
        /// A child waits for the ack of its parent when that is still pending (Baileys <c>sendMessage</c>), so the server knows the parent before the
        /// child arrives. A rejected parent (error ack) or a timeout fails the child.
        /// </summary>
        private async Task WaitForParentAck(ResolvedAssociation association, string jid)
        {
            var parentKey = association.ParentKey;
            var parentJid = string.IsNullOrEmpty(parentKey.RemoteJid) ? jid : parentKey.RemoteJid;
            if (PendingAcks.TryGet(PendingMessageAcks.Key(parentJid, parentKey.Id), out var pending) && !pending.Mutation)
            {
                await WaitForAck(pending, IsJidNewsletter(parentJid)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The <c>statusMentions</c> checks of Baileys <c>sendMessage</c>: only a <c>status@broadcast</c> status can mention, the targets are users
        /// (PN or LID) or groups, at most <see cref="GroupStatusUtil.MaxStatusMentions"/>. Returns the distinct targets.
        /// </summary>
        private static List<string> ValidateStatusMentions(string jid, IEnumerable<string>? requested)
        {
            var statusMentions = (requested ?? []).Distinct(StringComparer.Ordinal).ToList();
            if (statusMentions.Count == 0)
            {
                return statusMentions;
            }

            if (!IsJidStatusBroadcast(jid))
            {
                throw new Boom("Status mentions can only be sent with a status@broadcast status", new BoomData(400));
            }

            var invalid = statusMentions.Where(target => !IsJidGroup(target) && !IsPnUser(target) && !IsLidUser(target)).ToList();
            if (invalid.Count > 0)
            {
                throw new Boom($"Status mentions must be user or group JIDs: {string.Join(", ", invalid)}", new BoomData(400));
            }

            if (statusMentions.Count > GroupStatusUtil.MaxStatusMentions)
            {
                throw new Boom($"A status can mention at most {GroupStatusUtil.MaxStatusMentions} users or groups", new BoomData(400));
            }

            return statusMentions;
        }

        /// <summary>
        /// Tells each target that a status mentions them: groups get <c>groupStatusMentionMessage</c> with
        /// <c>&lt;meta is_group_status_mention="true"&gt;</c>, users <c>statusMentionMessage</c> with <c>&lt;meta is_status_mention="true"&gt;</c>
        /// (WASmaxMessageDeliverRegularRPC, WASmaxMessagePublishIndividualRPC). A failed notice is logged and does not undo the status.
        /// </summary>
        private async Task SendStatusMentionNotices(MessageKey statusKey, IReadOnlyList<string> targets)
        {
            var userJid = Creds.Me.ID;
            await Task.WhenAll(targets.Select(async target =>
            {
                try
                {
                    var notice = GenerateWAMessageFromContent(target, GroupStatusUtil.GenerateStatusMentionMessage(statusKey, target), new MessageGenerationOptions(null) { UserJid = userJid });
                    var meta = new BinaryNode("meta");
                    foreach (var (name, value) in GroupStatusUtil.GetStatusMentionMetaAttrs(target)) meta.attrs[name] = value;
                    await RelayMessage(target, notice.Message, new MessageRelayOptions { MessageID = notice.Key.Id, AdditionalNodes = [meta] }).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warn(new { ex.Message, target, statusId = statusKey.Id }, "failed to send status mention");
                }
            })).ConfigureAwait(false);
        }

        // serializes relays per group and per status broadcast, so sender-key chain order and sender-key memory updates stay in wire order
        private readonly BaileysCSharp.Core.Signal.LibSignal.AddressQueue groupRelayQueue = new();

        /// <summary>
        /// Baileys <c>resetGroupSenderKeyMemory</c>: forgets which devices of the group hold our sender key, so the next send distributes it
        /// again. Runs in the group's relay order.
        /// </summary>
        public Task ResetGroupSenderKeyMemory(string jid)
            => groupRelayQueue.RunAsync(jid, () => Keys.TransactionAsync(
                async () => await Keys.SetOneAsync(SignalKeyTypes.SenderKeyMemory, jid, null).ConfigureAwait(false),
                "sender-key-memory:" + jid));

        /// <summary>Baileys <c>relayMessage</c>: encrypts and sends <paramref name="message"/>; returns the message id.</summary>
        public Task<string> RelayMessage(string jid, Message message, IMessageRelayOptions options)
            => IsJidGroup(jid) || IsJidStatusBroadcast(jid)
                ? groupRelayQueue.RunAsync(jid, () => RelayMessageInternal(jid, message, options))
                : RelayMessageInternal(jid, message, options);

        private async Task<string> RelayMessageInternal(string jid, Message message, IMessageRelayOptions options)
        {
            var meId = Creds.Me.ID;
            var meLid = Creds.Me.LID;
            var isRetryResend = !string.IsNullOrEmpty(options.Participant?.Jid);
            // a retry resend always carries the device identity
            var shouldIncludeDeviceIdentity = isRetryResend;

            var jidDecoded = JidDecode(jid);
            var user = jidDecoded.User;
            var server = jidDecoded.Server;

            var statusId = "status@broadcast";
            var isNewsletter = server == "newsletter";
            var isGroup = server == "g.us";
            var isStatus = jid == statusId;
            var isLid = server == "lid";
            var isGroupOrStatus = isGroup || isStatus;

            options.MessageID = options.MessageID ?? GenerateMessageID();

            // Baileys: useUserDevicesCache = useUserDevicesCache !== false
            var useUserDevicesCache = options.UseUserDevicesCache != false;
            Message? reportingMessage = null;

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
                },
                MessageContextInfo = message.MessageContextInfo
            };

            // the caller's dictionary is not changed (a retry reuses it)
            var additionalAttributes = options.AdditionalAttributes != null
                ? new Dictionary<string, string>(options.AdditionalAttributes)
                : new Dictionary<string, string>();

            // devices that now hold our sender key; written after the send went out
            Dictionary<string, bool>? senderKeyMemoryUpdate = null;

            if (isRetryResend)
            {
                // when the retry request is not for a group
                // only send to the specific device that asked for a retry
                // otherwise the message is sent out to every device that should be a recipient.
                // The requester is not added to the fan-out: the retry block below builds its single <enc>, and encrypting
                // twice makes the server reject the stanza with 479 (#3082)
                if (!isGroup && !isStatus)
                {
                    additionalAttributes["device_fanout"] = "false";
                }

            }

            // the attributes every <enc> of this send carries (mediatype, native_flow_name, decrypt-fail)
            var mediaType = MessageStanzaUtil.GetEncMediaType(message);
            var associationType = message.MessageContextInfo?.MessageAssociation is { HasAssociationType: true } association ? association.AssociationType : (MessageAssociation.Types.AssociationType?)null;
            // a post waits for no ack, but a child that names it as its parent does (an edit has its own ack)
            var trackParentAck = !isRetryResend && !additionalAttributes.ContainsKey("edit");
            var isGroupStatusSend = false;
            var encAttrs = MessageStanzaUtil.BuildEncAttrs(message, mediaType);

            // stored before the send so a fast addon reply (vote, bot answer) already finds it
            if (!isRetryResend)
            {
                MessageSecretStore.Remember(new MessageKey { RemoteJid = destinationJid, FromMe = true, Id = options.MessageID }, message, SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds());
            }

            // the target of a revoke, cleaned up once the revoke has been sent
            var revokedKey = !isRetryResend && NormalizeMessageContent(message)?.ProtocolMessage is { Type: Message.Types.ProtocolMessage.Types.Type.Revoke } revoke && !string.IsNullOrEmpty(revoke.Key?.Id)
                ? revoke.Key
                : null;

            // a channel message is sent as plaintext: no sessions, no devices, no key-store transaction (an edit or delete holds the send until its ack)
            if (isNewsletter)
            {
                await RelayNewsletterMessage(jid, message, options).ConfigureAwait(false);
                return options.MessageID;
            }

            // encrypt + sender-key bookkeeping + send happen in one key-store transaction (Baileys relayMessage)
            await Keys.TransactionAsync(async () =>
            {
            {
                if (associationType == MessageAssociation.Types.AssociationType.HdImageDualUpload)
                {
                    binaryNodeContent.Add(MessageStanzaUtil.HdImageMetaNode());
                }

                // WA Web marks view once media on the stanza too, not only in the protobuf (WAWebSendMsgMetaNode)
                if (MessageStanzaUtil.IsViewOnceMedia(message))
                {
                    binaryNodeContent.Add(MessageStanzaUtil.ViewOnceMetaNode());
                }

                if (isGroupOrStatus && !isRetryResend) // Group and Status
                {
                    var groupDirect = isGroup && options.GroupDirectReceivers != null;
                    // a status has no group metadata: its audience is the status jid list
                    GroupMetadataModel? groupData = null;
                    if (!isStatus)
                    {
                        // a group direct send checks its receivers against the live roster, not a cache that can lag
                        groupData = groupDirect ? null : await SocketConfig.CachedGroupMetadata(jid, CancellationToken.None);
                        groupData ??= await GroupMetaData(jid);
                    }

                    // a copy: the stored map only changes once the send went out
                    var senderKeyMap = new Dictionary<string, bool>();
                    if (!isStatus && await Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, jid) is { } storedMemory)
                    {
                        foreach (var (memoryJid, has) in storedMemory) senderKeyMap[memoryJid] = has;
                    }

                    var participantsList = groupData?.Participants?.Select(x => x.ID).ToList() ?? new List<string>();

                    if (groupData?.EphemeralDuration is > 0)
                    {
                        additionalAttributes["expiration"] = groupData.EphemeralDuration.Value.ToString();
                    }

                    if (isStatus && options.StatusJidList?.Count > 0)
                    {
                        participantsList.AddRange(options.StatusJidList);
                    }

                    if (isGroup)
                    {
                        additionalAttributes["addressing_mode"] = !string.IsNullOrEmpty(groupData?.AddressingMode) ? groupData!.AddressingMode! : "lid";
                    }

                    if (groupDirect)
                    {
                        // WAWebSendGroupDirectJob: the message goes to the receivers and my other devices only, with pairwise sessions
                        var direct = await BuildGroupDirectNodesAsync(groupData, options.GroupDirectReceivers!, additionalAttributes, meId, meLid, useUserDevicesCache, meMsg, message, encAttrs).ConfigureAwait(false);
                        participants.AddRange(direct.Nodes);
                        shouldIncludeDeviceIdentity = shouldIncludeDeviceIdentity || direct.ShouldIncludeDeviceIdentity;
                        // a bundle carries per-message tokens instead (WAWebReportingTokenUtils.genReportingTokenBodyForStanza)
                        reportingMessage = null;
                        // WAWebSendMsgCreateFanoutStanza adds an empty skmsg <enc> to group direct sends
                        var emptySkmsg = new BinaryNode() { tag = "enc", attrs = { { "v", "2" }, { "type", "skmsg" } } };
                        foreach (var attr in encAttrs) emptySkmsg.attrs[attr.Key] = attr.Value;
                        binaryNodeContent.Add(emptySkmsg);
                    }
                    else
                    {
                        if (isGroup)
                        {
                            // my own account always gets the sender key (my primary phone and other companions read the group too), also when the roster
                            // lacks me or lists me by phone number; the roster entry is replaced by my identity in the group's addressing
                            var ownGroupJid = JidNormalizedUser(additionalAttributes["addressing_mode"] == "lid" && !string.IsNullOrEmpty(meLid) ? meLid : meId);
                            var ownPnUser = JidDecode(meId)?.User;
                            var ownLidUser = string.IsNullOrEmpty(meLid) ? null : JidDecode(meLid)?.User;
                            participantsList.RemoveAll(p => JidDecode(p)?.User is { } u && (u == ownPnUser || u == ownLidUser));
                            participantsList.Add(ownGroupJid);
                        }

                        var additionalDevices = await GetUSyncDevices(participantsList.ToArray(), useUserDevicesCache, false);
                        devices.AddRange(additionalDevices);
                        Logger.Debug(new { jid, addressing = additionalAttributes.GetValueOrDefault("addressing_mode"), participants = participantsList.Count, devices = devices.Select(d => DeviceJid(d, isLid)).ToArray() }, "group devices");

                        var patched = SocketConfig.PatchMessageBeforeSending(message, []);
                        reportingMessage = patched;
                        var bytes = EncodeWAMessage(patched);

                        var groupAddressingMode = additionalAttributes.TryGetValue("addressing_mode", out var attrMode) && !string.IsNullOrEmpty(attrMode)
                            ? attrMode
                            : !string.IsNullOrEmpty(groupData?.AddressingMode) ? groupData!.AddressingMode! : "lid";
                        var groupSenderIdentity = groupAddressingMode == "lid" && !string.IsNullOrEmpty(meLid) ? meLid : meId;

                        var encGroup = await Repository.EncryptGroupMessageAsync(destinationJid, groupSenderIdentity, bytes);

                        var senderKeyJids = new List<string>();
                        // ensure a connection is established with every device
                        foreach (var item in devices)
                        {
                            var deviceJid = DeviceJid(item, isLid);
                            // hosted devices (and the hosted device id 99) never get a sender key
                            if (IsHostedLidUser(deviceJid) || IsHostedPnUser(deviceJid) || item.Device == 99) continue;
                            if (!(senderKeyMap.TryGetValue(deviceJid, out var hasKey) && hasKey))
                            {
                                senderKeyJids.Add(deviceJid);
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
                                    GroupId = destinationJid
                                }
                            };

                            var sessionError = await AssertSessionsForSend(senderKeyJids);
                            var anyDeviceHasKey = devices.Any(d => senderKeyMap.TryGetValue(DeviceJid(d, isLid), out var held) && held);

                            // devices that got no sender key stay out of sender-key-memory, so a later send keys them
                            ParticipantNode result;
                            try
                            {
                                result = await CreateParticipantNodesAsync(senderKeyJids.ToArray(), senderKeyMsg, encAttrs);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                // with no device able to decrypt the skmsg, the send has failed
                                if (!anyDeviceHasKey)
                                {
                                    if (sessionError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(sessionError).Throw();
                                    throw;
                                }

                                Logger.Warn(new { ex.Message, count = senderKeyJids.Count }, "could not send the sender key to any new device");
                                result = new ParticipantNode { Nodes = [] };
                            }

                            shouldIncludeDeviceIdentity = shouldIncludeDeviceIdentity || result.ShouldIncludeDeviceIdentity;

                            participants.AddRange(result.Nodes);
                            // only the devices that actually got the distribution message
                            senderKeyMemoryUpdate = result.Nodes.Length > 0
                                ? result.Nodes.ToDictionary(node => node.attrs["jid"], _ => true)
                                : null;
                        }

                        var skmsgNode = new BinaryNode()
                        {
                            tag = "enc",
                            attrs =
                            {
                                {"v","2" },
                                {"type","skmsg" },
                            },
                            content = encGroup.CipherText
                        };
                        foreach (var attr in encAttrs) skmsgNode.attrs[attr.Key] = attr.Value;
                        binaryNodeContent.Add(skmsgNode);
                    }
                }
                else
                {
                    // ADDRESSING CONSISTENCY (Baileys): own identity matches the conversation (LID for @lid chats, PN otherwise)
                    var ownId = isLid && !string.IsNullOrEmpty(meLid) ? meLid : meId;
                    var ownUser = JidDecode(ownId).User;
                    var mePnUser = JidDecode(meId).User;
                    var meLidUser = string.IsNullOrEmpty(meLid) ? null : JidDecode(meLid)?.User;

                    if (!isRetryResend)
                    {
                        var targetServer = isLid ? "lid" : "s.whatsapp.net";
                        devices.Add(new DeviceWithJid() { User = user, Device = 0, Server = targetServer, Jid = JidEncode(user, targetServer, 0) });
                        if (user != ownUser)
                        {
                            var ownForAddressing = isLid && !string.IsNullOrEmpty(meLid) ? meLidUser! : mePnUser;
                            devices.Add(new DeviceWithJid() { User = ownForAddressing, Device = 0, Server = targetServer, Jid = JidEncode(ownForAddressing, targetServer, 0) });
                        }

                        if (!(additionalAttributes.TryGetValue("category", out var category) && category == "peer"))
                        {
                            // replace the placeholders with the actual devices of us and the recipient, addressed consistently
                            devices.Clear();
                            var senderIdentity = isLid && !string.IsNullOrEmpty(meLid) ? JidEncode(meLidUser!, "lid") : JidEncode(mePnUser, "s.whatsapp.net");
                            devices.AddRange(await GetUSyncDevices([senderIdentity, jid], true, false));
                        }
                    }

                    if (!isRetryResend)
                    {
                        var allJids = new List<string>();
                        var meJids = new List<string>();
                        var otherJids = new List<string>();
                        foreach (var item in devices)
                        {
                            var addJid = DeviceJid(item, isLid);
                            // skip the exact sending device
                            if (addJid == meId || (!string.IsNullOrEmpty(meLid) && addJid == meLid)) continue;

                            if (IsOwnDevice(addJid))
                            {
                                meJids.Add(addJid);
                            }
                            else
                            {
                                otherJids.Add(addJid);
                            }
                            allJids.Add(addJid);
                        }

                        reportingMessage = SocketConfig.PatchMessageBeforeSending(message, [jid]);

                        var sessionError = await AssertSessionsForSend(allJids);

                        // own devices get the device sent message, also when one is classified with the others
                        var meNode = await EncryptOrThrowSessionError(sessionError, () => CreateParticipantNodesAsync(meJids.ToArray(), meMsg, encAttrs));
                        var otherNode = await EncryptOrThrowSessionError(sessionError, () => CreateParticipantNodesAsync(otherJids.ToArray(), message, encAttrs, meMsg));

                        participants.AddRange(meNode.Nodes);
                        participants.AddRange(otherNode.Nodes);
                        shouldIncludeDeviceIdentity = shouldIncludeDeviceIdentity || meNode.ShouldIncludeDeviceIdentity || otherNode.ShouldIncludeDeviceIdentity;
                    }
                }

                if (isRetryResend)
                {
                    // a single device asked for this message again: it gets one <enc> (group and status resends carry our sender key as a pairwise message)
                    var participantJid = options.Participant.Jid;
                    var isMe = IsOwnDevice(participantJid);

                    var messageToSend = message;
                    if (isGroupOrStatus)
                    {
                        string? groupSenderIdentity = null;
                        if (!string.IsNullOrEmpty(meLid) && await Repository.HasSenderKeyAsync(destinationJid, meLid))
                        {
                            groupSenderIdentity = meLid;
                        }
                        else if (await Repository.HasSenderKeyAsync(destinationJid, meId))
                        {
                            groupSenderIdentity = meId;
                        }

                        if (groupSenderIdentity != null)
                        {
                            try
                            {
                                var skdm = await Repository.GetSenderKeyDistributionMessageAsync(destinationJid, groupSenderIdentity);
                                messageToSend = message.Clone();
                                messageToSend.SenderKeyDistributionMessage = new Message.Types.SenderKeyDistributionMessage
                                {
                                    GroupId = destinationJid,
                                    AxolotlSenderKeyDistributionMessage = skdm.ToByteString(),
                                };
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Logger.Warn(new { ex.Message, jid = destinationJid }, "failed to build SKDM for retry, sending without it");
                            }
                        }
                    }

                    var encodedMessageToSend = isMe
                        ? EncodeWAMessage(new Message
                        {
                            DeviceSentMessage = new Message.Types.DeviceSentMessage { DestinationJid = destinationJid, Message = messageToSend }
                        })
                        : EncodeWAMessage(messageToSend);

                    // WAWebHandleRetryRequest ensures the requester's session before resending
                    await AssertSessions([participantJid], false);

                    var enc = await Repository.EncryptMessageAsync(participantJid, encodedMessageToSend);
                    Logger.Debug(new { jid = participantJid, type = enc.Type, address = new ProtocolAddress(participantJid).ToString(), isMe, count = options.Participant.Count }, "retry enc node");
                    binaryNodeContent.Add(MessageStanzaUtil.BuildRetryEncNode(enc.Type, enc.CipherText, options.Participant.Count, encAttrs));
                }
            }

            if (participants.Count > 0)
            {
                if (IsPeerCategory(additionalAttributes))
                {
                    // peer messages carry the single <enc> node directly instead of a participants list
                    var peerNode = PeerEncNode(participants);
                    if (peerNode != null)
                    {
                        binaryNodeContent.Add(peerNode);
                    }
                }
                else
                {
                    binaryNodeContent.Add(new BinaryNode()
                    {
                        tag = "participants",
                        attrs = { },
                        content = participants.ToArray()
                    });
                }
            }

            var stanza = new BinaryNode()
            {
                tag = "message",
                attrs = {
                        {"id", options.MessageID  },
                        {"to", destinationJid },
                        {"type", MessageStanzaUtil.GetMessageType(message) }
                }
            };

            foreach (var item in additionalAttributes)
            {
                stanza.attrs[item.Key] = item.Value;
            }

            // if the participant to send to is explicitly specified (generally retry recp)
            // ensure the message is only sent to that person
            // if a retry receipt is sent to everyone -- it'll fail decryption for everyone else who received the msg
            if (isRetryResend)
            {
                if (IsJidGroup(destinationJid))
                {
                    stanza.attrs["to"] = destinationJid;
                    stanza.attrs["participant"] = options.Participant.Jid;
                }
                else if (IsOwnDevice(options.Participant.Jid))
                {
                    // our other devices learn the chat from recipient, whether they are addressed by PN or LID
                    stanza.attrs["to"] = options.Participant.Jid;
                    stanza.attrs["recipient"] = destinationJid;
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

            AttachReportingToken(binaryNodeContent, reportingMessage, options, destinationJid, isNewsletter, isRetryResend);

            // WA Web never attaches tctoken to peer (AppStateSync) messages: the server rejects with 479
            var isPeerMessage = IsPeerCategory(additionalAttributes);
            var is1on1Send = !isGroup && !isRetryResend && !isStatus && !isNewsletter && !isPeerMessage;

            // resolve the destination to its LID for tctoken storage (matches the Signal session key pattern); expired tokens count as missing
            var sendToken = is1on1Send
                ? await TcTokenUtils.PrepareSendTokenAsync(Keys, destinationJid, GetLidForPn, SocketConfig.TimeProvider, Logger).ConfigureAwait(false)
                : new TcTokenUtils.SendToken(destinationJid, null, null);
            var tcTokenJid = sendToken.StorageJid;
            var existingTokenEntry = sendToken.Entry;
            var tcTokenBuffer = sendToken.Token;

            if (tcTokenBuffer is { Length: > 0 } && ServerProps.PrivacyTokenOn1to1)
            {
                binaryNodeContent.Add(new BinaryNode("tctoken", tcTokenBuffer));
            }

            if (options.AdditionalNodes is { Count: > 0 })
            {
                binaryNodeContent.AddRange(options.AdditionalNodes);
            }

            // a retry resends the stored post, so the wrapper alone also marks it (WAWebHandleRetryRequest)
            isGroupStatusSend = isGroup && (options.GroupStatus || GroupStatusUtil.HasGroupStatusWrapper(message));
            if (isGroupStatusSend)
            {
                var meta = binaryNodeContent.FirstOrDefault(node => node.tag == "meta");
                if (meta != null)
                {
                    meta.attrs["is_group_status"] = "true";
                }
                else
                {
                    binaryNodeContent.Add(new BinaryNode("meta") { attrs = { ["is_group_status"] = "true" } });
                }
            }

            stanza.content = binaryNodeContent.ToArray();

            Logger.Debug(new { msgId = options.MessageID }, $"sending message to {participants.Count} devices");

            if (trackParentAck)
            {
                await SendWithAckTracking(stanza, mutation: false, trackParentAck: true, awaitAck: options.AwaitServerAck).ConfigureAwait(false);
            }
            else
            {
                await SendNodeAsync(stanza).ConfigureAwait(false);
            }

            // mark devices as holding the sender key only after the distribution was sent
            if (senderKeyMemoryUpdate != null)
            {
                try
                {
                    await Keys.TransactionAsync(async () =>
                    {
                        var current = await Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, jid).ConfigureAwait(false);
                        var merged = new SenderKeyMemory();
                        if (current != null) foreach (var (memoryJid, has) in current) merged[memoryJid] = has;
                        foreach (var (memoryJid, has) in senderKeyMemoryUpdate) merged[memoryJid] = has;
                        await Keys.SetOneAsync(SignalKeyTypes.SenderKeyMemory, jid, merged).ConfigureAwait(false);
                    }, "sender-key-memory:" + jid).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warn(new { msgId = options.MessageID, ex.Message }, "message sent but sender-key delivery markers could not be saved");
                }
            }

            // fire-and-forget: issue our token to the contact AFTER the send (WA Web skips protocol messages and PSA / bot contacts)
            var isProtocolMsg = NormalizeMessageContent(message)?.ProtocolMessage != null;
            // Baileys issueTcTokenIfNeeded: only regular users (not PSA, bots or Meta AI) get our token
            var isRegularUser = TcTokenUtils.IsRegularUser(JidNormalizedUser(destinationJid));
            if (is1on1Send && !isProtocolMsg && isRegularUser
                && TcTokenUtils.ShouldSendNewTcToken(existingTokenEntry?.SenderTimestamp, SocketConfig.TimeProvider))
            {
                StartTcTokenIssuance(destinationJid, tcTokenJid);
            }

            // Baileys: cache the sent message so a retry receipt can be answered without getMessage (not for single-device resends)
            if (SocketConfig.EnableRecentMessageCache && !isRetryResend)
            {
                RetryManager.AddRecentMessage(destinationJid, options.MessageID, message, groupStatus: isGroupStatusSend);
            }
            }, meId);

            if (revokedKey != null)
            {
                // WhatsApp Web drops the secret of a message it revokes. Done only after the send, so a revoke that fails to go out leaves the message usable
                var forgotten = revokedKey.CloneWithExtras();
                forgotten.RemoteJid = destinationJid;
                _ = MessageSecretStore.ForgetAsync([forgotten]);
            }

            return options.MessageID;
        }

        private static bool IsPeerCategory(IReadOnlyDictionary<string, string>? attributes)
            => attributes != null && attributes.TryGetValue("category", out var category) && category == "peer";

        /// <summary>Baileys: <c>participants[0]?.content?.[0]</c>, the encrypted payload of the first participant.</summary>
        internal static BinaryNode? PeerEncNode(IReadOnlyList<BinaryNode> participants)
            => participants.Count > 0 && participants[0].content is BinaryNode[] { Length: > 0 } children ? children[0] : null;

        /// <summary>
        /// Baileys <c>sendPeerDataOperationMessage</c>: wraps <paramref name="pdoMessage"/> in a protocol message and sends it to our own primary
        /// device (category <c>peer</c>, <c>push_priority</c> <c>high_force</c>, <c>meta appdata=default</c>). Returns the message id.
        /// </summary>
        public async Task<string> SendPeerDataOperationMessage(Message.Types.PeerDataOperationRequestMessage pdoMessage)
        {
            if (string.IsNullOrEmpty(Creds?.Me?.ID))
            {
                throw new Boom("Not authenticated");
            }

            var meJid = JidNormalizedUser(Creds.Me.ID);
            return await RelayMessage(meJid, BuildPeerDataOperationMessage(pdoMessage), BuildPeerRelayOptions()).ConfigureAwait(false);
        }

        internal static Message BuildPeerDataOperationMessage(Message.Types.PeerDataOperationRequestMessage pdoMessage) => new()
        {
            ProtocolMessage = new Message.Types.ProtocolMessage
            {
                PeerDataOperationRequestMessage = pdoMessage,
                Type = Message.Types.ProtocolMessage.Types.Type.PeerDataOperationRequestMessage,
            },
        };

        internal static MessageRelayOptions BuildPeerRelayOptions() => new()
        {
            AdditionalAttributes = new Dictionary<string, string>
            {
                ["category"] = "peer",
                ["push_priority"] = "high_force",
            },
            AdditionalNodes = [new BinaryNode("meta") { attrs = { ["appdata"] = "default" } }],
        };


        internal void AttachReportingToken(List<BinaryNode> content, Message? reportingMessage, IMessageRelayOptions options, string destinationJid, bool isNewsletter, bool isRetryResend)
        {
            if (isNewsletter || isRetryResend || reportingMessage?.MessageContextInfo?.MessageSecret is not { Length: > 0 }
                || !ReportingUtils.ShouldIncludeReportingToken(reportingMessage))
            {
                return;
            }

            try
            {
                // Baileys encodes with the random padding, which breaks the field walk for most pad lengths; the token is over the plain encoding
                // proto string setters throw on null: only set the optional participant when there is one
                var key = new MessageKey { Id = options.MessageID ?? "", FromMe = true, RemoteJid = destinationJid };
                if (!string.IsNullOrEmpty(options.Participant?.Jid)) key.Participant = options.Participant!.Jid;
                var node = ReportingUtils.GetMessageReportingToken(reportingMessage.ToByteArray(), reportingMessage, key);
                if (node != null)
                {
                    content.Add(node);
                    Logger.Trace(new { jid = destinationJid }, "added reporting token to message");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { jid = destinationJid, ex.Message }, "failed to attach reporting token");
            }
        }

        /// <summary>Baileys <c>issuePrivacyTokens</c>: sends our trusted-contact token for the given jids.</summary>
        protected async Task<BinaryNode> IssuePrivacyTokens(IEnumerable<string> jids, long? timestamp = null)
        {
            var t = (timestamp ?? SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds()).ToString();
            return await Query(new BinaryNode("iq")
            {
                attrs =
                {
                    ["to"] = S_WHATSAPP_NET,
                    ["type"] = "set",
                    ["xmlns"] = "privacy",
                },
                content = new BinaryNode[]
                {
                    new BinaryNode("tokens", jids.Select(jid => new BinaryNode("token")
                    {
                        attrs = { ["jid"] = JidNormalizedUser(jid), ["t"] = t, ["type"] = "trusted_contact" },
                    }).ToArray()),
                },
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The post-send part of Baileys <c>relayMessage</c>: issue our token to the contact, store the one in the response and record the
        /// issuance time as <c>senderTimestamp</c>. Never throws; one issuance per storage id at a time.
        /// </summary>
        private void StartTcTokenIssuance(string destinationJid, string tcTokenJid)
        {
            lock (inFlightTcTokenIssuance)
            {
                if (!inFlightTcTokenIssuance.Add(tcTokenJid)) return;
            }

            _ = DetachedTask.Run(async () =>
            {
                try
                {
                    var issueTimestamp = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds();
                    var issueJid = await TcTokenUtils.ResolveIssuanceJidAsync(destinationJid, ServerProps.LidTrustedTokenIssueToLid, GetLidForPn, GetPnForLid).ConfigureAwait(false);
                    var result = await IssuePrivacyTokens([issueJid], issueTimestamp).ConfigureAwait(false);
                    await TcTokenUtils.StoreTcTokensFromIqResultAsync(result, tcTokenJid, Keys, GetLidForPn).ConfigureAwait(false);

                    // the entry read-modify-write and the index merge are one atomic step (Baileys commitTcTokenWithIndex)
                    await TcTokenUtils.CommitTcTokenWithIndexAsync(Keys, [tcTokenJid], new Dictionary<string, Func<TcTokenEntry?, TcTokenEntry?>>
                    {
                        [tcTokenJid] = current => new TcTokenEntry
                        {
                            Token = current?.Token ?? [],
                            Timestamp = current?.Timestamp,
                            SenderTimestamp = issueTimestamp,
                        },
                    }).ConfigureAwait(false);
                    TcTokens.Track(tcTokenJid);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug(new { jid = destinationJid, ex.Message }, "fire-and-forget tctoken issuance failed");
                }
                finally
                {
                    lock (inFlightTcTokenIssuance) inFlightTcTokenIssuance.Remove(tcTokenJid);
                }
            });
        }

        /// <summary>
        /// Baileys <c>isOwnDevice</c>: whether <paramref name="deviceJid"/> is one of our devices. <c>areJidsSameUser</c> compares only the user
        /// part and a PN can share its digits with our LID, so a LID device is matched against our LID and every other device against our PN.
        /// </summary>
        internal static bool IsOwnDevice(string? deviceJid, string? meId, string? meLid)
            => !string.IsNullOrEmpty(deviceJid) && (IsLidUser(deviceJid) || IsHostedLidUser(deviceJid)
                ? !string.IsNullOrEmpty(meLid) && AreJidsSameUser(deviceJid, meLid)
                : AreJidsSameUser(deviceJid, meId));

        private bool IsOwnDevice(string? deviceJid) => IsOwnDevice(deviceJid, Creds.Me?.ID, Creds.Me?.LID);

        /// <summary>
        /// Baileys <c>createParticipantNodes</c>: one <c>&lt;to&gt;&lt;enc/&gt;&lt;/to&gt;</c> per recipient. A recipient that cannot be encrypted for is
        /// logged and skipped (reported in <see cref="ParticipantNode.Failures"/>); only when every recipient fails the send fails (500).
        /// Own devices other than the sending one get <paramref name="dsmMessage"/> instead of <paramref name="message"/> when it is given.
        /// </summary>
        public async Task<ParticipantNode> CreateParticipantNodesAsync(string[] jids, Message message, Dictionary<string, string>? attrs, Message? dsmMessage = null)
        {
            var result = new ParticipantNode { Nodes = [] };
            var patched = SocketConfig.PatchMessageBeforeSending(message, jids);
            var bytes = EncodeWAMessage(patched);
            var dsmBytes = dsmMessage != null ? EncodeWAMessage(dsmMessage) : null;
            var meId = Creds.Me?.ID;
            var meLid = Creds.Me?.LID;

            var nodes = new List<BinaryNode>();
            var failures = new List<(string Jid, Exception Cause)>();

            foreach (var jid in jids)
            {
                if (string.IsNullOrEmpty(jid)) continue;
                try
                {
                    var toEncrypt = bytes;
                    if (dsmBytes != null)
                    {
                        var isExactSenderDevice = jid == meId || (!string.IsNullOrEmpty(meLid) && jid == meLid);
                        if (IsOwnDevice(jid) && !isExactSenderDevice)
                        {
                            toEncrypt = dsmBytes;
                            Logger.Debug(new { jid }, "Using DSM for own device");
                        }
                    }

                    var enc = await Repository.EncryptMessageAsync(jid, toEncrypt).ConfigureAwait(false);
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

                    nodes.Add(new BinaryNode()
                    {
                        tag = "to",
                        attrs = { { "jid", jid } },
                        content = new BinaryNode[] { encNode }
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add((jid, ex));
                    Logger.Error(new { jid, ex.Message }, "Failed to encrypt for recipient");
                }
            }

            if (nodes.Count == 0 && failures.Count > 0)
            {
                // every recipient failed: say which causes, so the log shows why instead of only the generic text
                throw new Boom("All encryptions failed", new BoomData((int)System.Net.HttpStatusCode.InternalServerError, new Dictionary<string, string>
                {
                    ["failed"] = string.Join(", ", failures.Select(f => $"{f.Jid}: {f.Cause.Message}")),
                    ["firstCause"] = failures[0].Cause.Message,
                }));
            }

            if (failures.Count > 0)
            {
                Logger.Warn(new { succeededCount = nodes.Count, failedCount = failures.Count, failed = failures.Select(f => new { f.Jid, error = f.Cause.Message }) },
                    "createParticipantNodes: partial encryption failure");
            }

            Logger.Debug(new { recipients = nodes.Select(n => new { jid = n.attrs["jid"], type = ((BinaryNode[])n.content!)[0].attrs["type"], address = new ProtocolAddress(n.attrs["jid"]).ToString(), dsm = dsmBytes != null && IsOwnDevice(n.attrs["jid"]) && n.attrs["jid"] != meId && n.attrs["jid"] != meLid }).ToArray(), failed = failures.Select(f => f.Jid).ToArray() }, "participant enc nodes");

            result.Nodes = nodes.ToArray();
            result.Failures = failures;
            return result;
        }

        // ------------------------------------------------------------------------------------------------ group history

        /// <summary>Baileys <c>resolveGroupDirectRecipients</c>: maps receivers to the participant ids of the group, so the fanout uses the group's addressing.</summary>
        internal static List<string> ResolveGroupDirectRecipients(IEnumerable<string> receivers, IEnumerable<GroupParticipantModel> participants)
        {
            var result = new List<string>();
            var roster = participants.ToList();
            foreach (var receiver in receivers)
            {
                var participant = roster.FirstOrDefault(p =>
                    AreJidsSameUser(p.ID, receiver)
                    || (!string.IsNullOrEmpty(p.Lid) && AreJidsSameUser(p.Lid, receiver))
                    || (!string.IsNullOrEmpty(p.PhoneNumber) && AreJidsSameUser(p.PhoneNumber, receiver)));
                if (participant != null)
                {
                    var id = JidNormalizedUser(participant.ID);
                    if (!result.Contains(id)) result.Add(id);
                }
            }

            return result;
        }

        /// <summary>
        /// The participant nodes of a group direct send (WAWebSendGroupDirectJob): the receivers' devices get the message and my other devices the
        /// device sent wrapper, all with pairwise sessions. A receiver that left the group meanwhile fails the send (409), one without a reachable
        /// device too (500), as the bundle and its notice already name every receiver.
        /// </summary>
        private async Task<ParticipantNode> BuildGroupDirectNodesAsync(GroupMetadataModel? groupData, IReadOnlyList<string> groupDirectReceivers, IReadOnlyDictionary<string, string> additionalAttributes,
            string meId, string? meLid, bool useUserDevicesCache, Message meMsg, Message message, Dictionary<string, string> encAttrs)
        {
            var groupAddressingMode = additionalAttributes.TryGetValue("addressing_mode", out var mode) && !string.IsNullOrEmpty(mode) ? mode : "lid";
            var meForGroup = JidNormalizedUser(groupAddressingMode == "lid" && !string.IsNullOrEmpty(meLid) ? meLid : meId);
            // WAWebGroupHistorySendGroupMsgJobUtils: only receivers that are participants, plus me
            var groupParticipants = groupData?.Participants ?? [];
            // the bundle and its notice already name every receiver, so one that left in the meantime fails the send
            var departed = groupDirectReceivers.Where(receiver => ResolveGroupDirectRecipients([receiver], groupParticipants).Count == 0).ToList();
            if (departed.Count > 0)
            {
                throw new Boom("some receivers are no longer participants of the group", new BoomData(409, new Dictionary<string, string> { ["receivers"] = string.Join(",", departed) }));
            }

            var recipients = ResolveGroupDirectRecipients(groupDirectReceivers, groupParticipants);
            if (recipients.Count == 0)
            {
                throw new Boom("no receivers given for a group direct send", new BoomData(400));
            }

            var groupDevices = await GetUSyncDevices([.. recipients, meForGroup], useUserDevicesCache, false).ConfigureAwait(false);
            var mePnUser = JidDecode(meId).User;
            var meLidUser = string.IsNullOrEmpty(meLid) ? null : JidDecode(meLid)?.User;
            var meRecipients = new List<string>();
            var otherRecipients = new List<string>();
            foreach (var device in groupDevices)
            {
                if (device.Jid == meId || device.Jid == meLid || TcTokenUtils.IsJidBot(device.Jid))
                {
                    continue;
                }

                if (device.User == mePnUser || device.User == meLidUser)
                {
                    meRecipients.Add(device.Jid);
                }
                else
                {
                    otherRecipients.Add(device.Jid);
                }
            }

            var sessionError = await AssertSessionsForSend([.. meRecipients, .. otherRecipients]).ConfigureAwait(false);
            var meResult = await EncryptOrThrowSessionError(sessionError, () => CreateParticipantNodesAsync(meRecipients.ToArray(), meMsg, encAttrs)).ConfigureAwait(false);
            var otherResult = await EncryptOrThrowSessionError(sessionError, () => CreateParticipantNodesAsync(otherRecipients.ToArray(), message, encAttrs)).ConfigureAwait(false);

            // every receiver needs at least one device node, or the bundle would name a receiver it never reached
            var deliveredUsers = otherResult.Nodes.Select(node => JidDecode(node.attrs["jid"])?.User).ToHashSet();
            var undelivered = recipients.Where(recipient =>
            {
                var recipientUser = JidDecode(recipient)?.User;
                return recipientUser != mePnUser && recipientUser != meLidUser && !deliveredUsers.Contains(recipientUser);
            }).ToList();
            if (undelivered.Count > 0)
            {
                throw new Boom("could not encrypt the message for every receiver", new BoomData(500, new Dictionary<string, string> { ["receivers"] = string.Join(",", undelivered) }));
            }

            return new ParticipantNode
            {
                Nodes = [.. meResult.Nodes, .. otherResult.Nodes],
                ShouldIncludeDeviceIdentity = meResult.ShouldIncludeDeviceIdentity || otherResult.ShouldIncludeDeviceIdentity,
            };
        }

        /// <summary>
        /// Baileys <c>sendGroupHistory</c>: sends recent group messages to new members, like WhatsApp's "Send message history".
        /// Baileys keeps no message store, so the app passes the messages it has for the group. The ones WA Web would share are picked (last 30 days, at
        /// most 100, supported types), packed into a GroupHistory bundle, zlib compressed, encrypted and uploaded as <c>group-history</c> media. The
        /// <c>MessageHistoryBundle</c> message goes to the receivers and my other devices only, with pairwise sessions (WAWebSendGroupDirectJob). After the
        /// server acknowledges it, a <c>MessageHistoryNotice</c> goes to the whole group. WhatsApp only lets admins send history, or every member when
        /// the group's <c>MemberShareGroupHistoryMode</c> is <c>all_member_share</c>. The library does not remember who already received the history:
        /// every call sends to every receiver given.
        /// </summary>
        public async Task<SendGroupHistoryResult> SendGroupHistory(string groupJid, IReadOnlyList<string> receivers, IEnumerable<WebMessageInfo> messages, SendGroupHistoryOptions? options = null)
        {
            options ??= new SendGroupHistoryOptions();
            if (!IsJidGroup(groupJid))
            {
                throw new Boom("group history can only be sent to a group", new BoomData(400));
            }

            if (receivers.Count == 0)
            {
                throw new Boom("no history receivers given", new BoomData(400));
            }

            // WA Web names the receivers by their participant id, so a LID group gets LIDs
            var cachedMeta = await SocketConfig.CachedGroupMetadata(groupJid, CancellationToken.None).ConfigureAwait(false);
            bool ResolvesAll(IEnumerable<GroupParticipantModel> participants) => receivers.All(receiver => ResolveGroupDirectRecipients([receiver], participants).Count > 0);
            // a cache from before a receiver joined must not reject them, so an incomplete match reads the live roster
            var groupData = cachedMeta?.Participants != null && ResolvesAll(cachedMeta.Participants)
                ? cachedMeta
                : await GroupMetaData(groupJid).ConfigureAwait(false);
            var historyReceivers = ResolveGroupDirectRecipients(receivers, groupData?.Participants ?? []);
            if (historyReceivers.Count == 0)
            {
                throw new Boom("none of the receivers is a participant of the group", new BoomData(400));
            }

            if (options.TimeLimitSeconds is { } requested && !(double.IsFinite(requested) && requested > 0))
            {
                throw new Boom("timeLimitSeconds must be a positive number", new BoomData(400));
            }

            // a longer window than WA Web's 30 days is not allowed; shorter ones share less
            var timeLimitSeconds = (long)Math.Min(options.TimeLimitSeconds ?? GroupHistoryUtil.GroupHistoryTimeLimitSeconds, GroupHistoryUtil.GroupHistoryTimeLimitSeconds);
            var selectionNow = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds();
            var selected = GroupHistoryUtil.SelectGroupHistoryMessages(groupJid, messages, new SelectGroupHistoryOptions { Now = selectionNow, Limit = options.Limit, TimeLimitSeconds = timeLimitSeconds });
            if (selected.Count == 0)
            {
                throw new Boom("none of the messages can be shared as group history", new BoomData(400));
            }

            var pins = GroupHistoryUtil.SelectOutOfWindowPinnedMessages(groupJid, options.PinnedMessages ?? [], selected, new SelectGroupHistoryOptions { Now = selectionNow, TimeLimitSeconds = timeLimitSeconds });
            // only comments on bundled messages (in-window or pinned), so every imported comment has its parent
            var bundledById = new Dictionary<string, List<MessageKey>>(StringComparer.Ordinal);
            foreach (var msg in selected.Concat(pins))
            {
                if (string.IsNullOrEmpty(msg.Key.Id)) continue;
                if (!bundledById.TryGetValue(msg.Key.Id, out var sameId)) bundledById[msg.Key.Id] = sameId = new List<MessageKey>();
                sameId.Add(msg.Key);
            }

            static bool SameAuthor(MessageKey a, MessageKey b)
                => a.FromMe || b.FromMe
                    ? a.FromMe == b.FromMe
                    : !string.IsNullOrEmpty(a.Participant) && AreJidsSameUser(a.Participant, string.IsNullOrEmpty(b.Participant) ? null : b.Participant);
            bool HasBundledParent(MessageKey? parent)
            {
                if (parent == null || string.IsNullOrEmpty(parent.Id) || !bundledById.TryGetValue(parent.Id, out var candidates)) return false;
                // a parent that names its author must match it; an ID-only parent may use the only candidate
                if (parent.FromMe || !string.IsNullOrEmpty(parent.Participant)) return candidates.Any(key => SameAuthor(key, parent));
                return candidates.Count == 1;
            }

            var group = JidNormalizedUser(groupJid);
            var comments = (options.CommentMessages ?? []).Where(msg =>
                !string.IsNullOrEmpty(msg.Key?.Id)
                && !string.IsNullOrEmpty(msg.Key.RemoteJid)
                && JidNormalizedUser(msg.Key.RemoteJid) == group
                && !GroupHistoryUtil.IsExpiredDisappearingMessage(msg, selectionNow)
                && HasBundledParent(msg.CommentMetadata?.CommentParentKey)).ToList();
            // like the other inputs, the theme must belong to this group
            var theme = options.ThemeMessage is { } candidate
                && !string.IsNullOrEmpty(candidate.Key?.RemoteJid)
                && JidNormalizedUser(candidate.Key.RemoteJid) == group
                && !GroupHistoryUtil.IsExpiredDisappearingMessage(candidate, selectionNow)
                    ? candidate
                    : null;
            var pollLists = GroupHistoryUtil.BuildPollAddOptionLists(selected, options.PollAddOptionMessages ?? [], selectionNow);
            // receivers stop decoding past this many records, so a larger bundle would import nothing
            var recordCount = selected.Count + pins.Count + comments.Count + (theme != null ? 1 : 0) + pollLists.Sum(list => 1 + list.Messages.Count);
            if (recordCount > GroupHistoryUtil.GroupHistoryMaxRecords)
            {
                throw new Boom("group history bundle has too many records", new BoomData(413));
            }

            var encodedHistory = GroupHistoryUtil.EncodeGroupHistory(new GroupHistory
            {
                Messages = selected.Select(GroupHistoryUtil.ToGroupHistoryWebMessageInfo).ToList(),
                OutOfWindowPinnedMessages = pins.Count > 0 ? pins.Select(GroupHistoryUtil.ToGroupHistoryWebMessageInfo).ToList() : null,
                CommentMessages = comments.Count > 0 ? comments.Select(GroupHistoryUtil.ToGroupHistoryWebMessageInfo).ToList() : null,
                ThemeMessage = theme != null ? GroupHistoryUtil.ToGroupHistoryWebMessageInfo(theme) : null,
                UncountedAssociatedMessageLists = pollLists.Count > 0 ? pollLists : null,
            });
            // receivers refuse bundles past these limits, so an oversized one is not uploaded at all
            if (encodedHistory.Length > GroupHistoryUtil.GroupHistoryMaxInflatedBytes)
            {
                throw new Boom("group history bundle is too large", new BoomData(413));
            }

            var plaintext = GroupHistoryUtil.CompressGroupHistory(encodedHistory);
            // AES-CBC padding adds up to 16 bytes and the MAC 10
            if (plaintext.Length + 26 > GroupHistoryUtil.GroupHistoryMaxDownloadBytes)
            {
                throw new Boom("group history bundle is too large", new BoomData(413));
            }

            await using var encrypted = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(plaintext), "group-history").ConfigureAwait(false);
            // a message whose timer ran out while the bundle was built must not be uploaded
            var uploadNow = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds();
            var bundledRecords = selected.Concat(pins).Concat(comments).Concat(theme != null ? [theme] : []).Concat(pollLists.SelectMany(list => list.Messages));
            if (bundledRecords.Any(msg => GroupHistoryUtil.IsExpiredDisappearingMessage(msg, uploadNow)))
            {
                throw new Boom("a bundled message expired while the bundle was built", new BoomData(409));
            }

            var uploaded = await WaUploadToServer(encrypted.EncWriteStream, new MediaUploadOptions
            {
                MediaType = "group-history",
                FileEncSha256B64 = Convert.ToBase64String(encrypted.FileEncSha256),
                TimeOutMs = options.MediaUploadTimeoutMs,
            }).ConfigureAwait(false);

            // the bundle has no field for a full URL, so an upload without a direct path cannot be downloaded
            if (string.IsNullOrEmpty(uploaded?.DirectPath))
            {
                throw new Boom("group history upload returned no direct path", new BoomData(502));
            }

            var metadata = new Message.Types.MessageHistoryMetadata
            {
                // the timestamp of the oldest bundled message
                OldestMessageTimestampInWindow = (long)selected[^1].MessageTimestamp,
                MessageCount = selected.Count,
            };
            metadata.HistoryReceivers.AddRange(historyReceivers);

            var userJid = Creds.Me.ID;
            var bundleSecret = RandomNumberGenerator.GetBytes(32);
            var reportingNode = GroupHistoryUtil.BuildGroupHistoryReportingNode(
                GroupHistoryUtil.GenerateGroupHistoryReportingTokens(encodedHistory, bundleSecret, JidNormalizedUser(string.IsNullOrEmpty(Creds.Me.LID) ? userJid : Creds.Me.LID), groupJid));
            var bundle = GenerateWAMessageFromContent(groupJid, new Message
            {
                MessageHistoryBundle = new Message.Types.MessageHistoryBundle
                {
                    Mimetype = GroupHistoryUtil.GroupHistoryMimetype,
                    FileSha256 = Google.Protobuf.ByteString.CopyFrom(encrypted.FileSha256),
                    FileEncSha256 = Google.Protobuf.ByteString.CopyFrom(encrypted.FileEncSha256),
                    MediaKey = Google.Protobuf.ByteString.CopyFrom(encrypted.MediaKey),
                    DirectPath = uploaded.DirectPath,
                    MediaKeyTimestamp = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds(),
                    MessageHistoryMetadata = metadata,
                },
                MessageContextInfo = new MessageContextInfo { MessageSecret = Google.Protobuf.ByteString.CopyFrom(bundleSecret) },
            }, new MessageGenerationOptions(null) { UserJid = userJid });

            var sendNotice = options.SendNotice;
            // WAWebSendHistoryBundleAction: the notice only follows an acknowledged bundle, so the send waits for this stanza's own ack (an error ack
            // rejects) before the notice goes out
            await RelayMessageInternal(groupJid, bundle.Message, new MessageRelayOptions
            {
                MessageID = bundle.Key.Id,
                GroupDirectReceivers = historyReceivers,
                AdditionalNodes = reportingNode != null ? [reportingNode] : null,
                AwaitServerAck = sendNotice,
            }).ConfigureAwait(false);
            if (sendNotice)
            {
                // RelayMessageInternal returned after the server acked the bundle
                bundle.Status = WebMessageInfo.Types.Status.ServerAck;
            }

            if (SocketConfig.EmitOwnEvents)
            {
                await UpsertMessage(bundle, MessageEventType.Append).ConfigureAwait(false);
            }

            var result = new SendGroupHistoryResult { Bundle = bundle, SharedMessageKeys = selected.Select(msg => msg.Key).ToList() };
            if (!sendNotice)
            {
                return result;
            }

            var notice = GenerateWAMessageFromContent(groupJid, new Message { MessageHistoryNotice = new Message.Types.MessageHistoryNotice { MessageHistoryMetadata = metadata } },
                new MessageGenerationOptions(null) { UserJid = userJid });
            try
            {
                // the notice is a sender-key group send, so it takes the group relay lock like any other
                await RelayMessage(groupJid, notice.Message, new MessageRelayOptions { MessageID = notice.Key.Id }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the bundle is already delivered; report the notice failure without losing the result
                Logger.Warn(new { ex.Message, group = groupJid, bundle = bundle.Key.Id }, "failed to send the group history notice");
                result.NoticeError = ex;
                return result;
            }

            if (SocketConfig.EmitOwnEvents)
            {
                await UpsertMessage(notice, MessageEventType.Append).ConfigureAwait(false);
            }

            result.Notice = notice;
            return result;
        }

        public string GetMediaType(Message message) => MessageStanzaUtil.GetMediaType(message)!;

    }
}
