using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using Proto;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.ProcessMessageUtil;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Socket
{
    public abstract class MessagesReceiveSocket : MessagesSendSocket
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                nodeMutex.Dispose();
                retryMutex.Dispose();
                callLocks.Dispose();
                connectionTap?.Dispose();
            }
        }
        //public bool SendActiveReceipts;
        /// <summary>Retry requests sent / answered per message (forwards to the retry manager; Baileys <c>maxMsgRetryCount</c>).</summary>
        public long MaxMsgRetryCount
        {
            get => RetryManager.MaxMsgRetryCount;
            set => RetryManager.MaxMsgRetryCount = (int)value;
        }
        private readonly ProcessingMutex nodeMutex = new ProcessingMutex();
        // retry requests are sent one at a time, each followed by RetryRequestDelayMs (Baileys retryMutex)
        private readonly ProcessingMutex retryMutex = new ProcessingMutex();
        private readonly OfflineNodeProcessor offlineNodeProcessor;
        private readonly PlaceholderResender placeholderResender;
        private readonly MexNotificationHandler mexNotifications;

        protected MessagesReceiveSocket([NotNull] SocketConfig config) : base(config)
        {
            identityAssertDebounce = new IdentityDebounceCache(config.TimeProvider);
            placeholderResender = new PlaceholderResender(
                PlaceholderResends,
                SendPeerDataOperationMessage,
                () => !string.IsNullOrEmpty(Creds?.Me?.ID),
                config.TimeProvider,
                Logger);
            mexNotifications = new MexNotificationHandler(
                Ev,
                Logger,
                config.TimeProvider,
                mappings => Repository.LidMapping.StoreLidPnMappingsAsync(mappings),
                jid => SocketConfig.ShouldIgnoreJid(jid));
            events["CB:message"] = node => ProcessNode(OfflineNodeTypes.Message, node, "processing message", HandleMessage);
            // WhatsApp delivers contacts' status updates as a <status> stanza shaped like a status@broadcast <message>. Until it is
            // answered the server redelivers it on every reconnect and ends the stream (stream:error with an ack of class status)
            events["CB:status"] = node => ProcessNode(OfflineNodeTypes.Status, node, "processing status", HandleStatus);
            events["CB:call"] = node => ProcessNode(OfflineNodeTypes.Call, node, "handling call", HandleCall);
            events["CB:receipt"] = node => ProcessNode(OfflineNodeTypes.Receipt, node, "handling receipt", HandleReceipt);
            events["CB:notification"] = node => ProcessNode(OfflineNodeTypes.Notification, node, "handling notification", HandleNotification);
            events["CB:ack,class:message"] = OnHandleAck;

            offlineNodeProcessor = new OfflineNodeProcessor(
                new Dictionary<string, Func<BinaryNode, Task>>
                {
                    [OfflineNodeTypes.Message] = HandleMessage,
                    [OfflineNodeTypes.Status] = HandleStatus,
                    [OfflineNodeTypes.Call] = HandleCall,
                    [OfflineNodeTypes.Receipt] = HandleReceipt,
                    [OfflineNodeTypes.Notification] = HandleNotification,
                },
                isOpen: () => IsConnected,
                onUnexpectedError: OnUnexpectedError);

            connectionTap = EV.OnSync(BaileysEvents.ConnectionUpdate, Connection_Update);
        }

        protected override Task WaitForOfflineNodesAsync() => offlineNodeProcessor.WaitForIdleAsync();

        private IDisposable? connectionTap;

        private void Connection_Update(ConnectionUpdate e)
        {
            if (e.IsOnline.HasValue)
            {
                SendActiveReceipts = e.IsOnline.Value;
                Logger.Trace($"sendActiveReceipts set to '{SendActiveReceipts}'");
            }

            // a pending tctoken index save must not fire after the connection closed
            if (e.Connection == WAConnectionState.Close)
            {
                TcTokens.CancelPendingSave();
                // nobody will ack what was sent on the closed connection
                PendingAcks.FinishAll(new Boom("Connection Closed", new BoomData((int)DisconnectReason.ConnectionClosed)));
            }

            // prune expired tctokens when coming online, at most once per 24 hours (WA Web CLEAN_TC_TOKENS)
            if (e.IsOnline == true && TcTokens.TryBeginPrune())
            {
                _ = DetachedTask.Run(TcTokens.PruneExpiredAsync);
            }
        }

        #region messages-recv

        public async Task<bool> ProcessNodeWithBuffer(BinaryNode node, string identifier, Func<BinaryNode, Task> action)
        {
            // Baileys processNodeWithBuffer: buffer, run, flush (also on error), strictly one node at a time
            return await nodeMutex.RunAsync(async () =>
            {
                // a ref-counted scope: the last hold released flushes, so this never flushes the login buffer (Buffer() hold) early
                using var scope = EV.BeginBuffer();
                try
                {
                    await action(node).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OnUnexpectedError(ex, identifier);
                }

                return true;
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>processNode</c>: ignored JIDs are acked and dropped, stanzas flagged <c>offline</c> are queued for the sequential offline
        /// loop (never blocking the dispatcher), live stanzas run buffered right away.
        /// </summary>
        private async Task<bool> ProcessNode(string type, BinaryNode node, string identifier, Func<BinaryNode, Task> exec)
        {
            var from = node.getattr("from");
            var ignoreJid = from;
            if (type == OfflineNodeTypes.Receipt && from != null)
            {
                var isLid = from.Contains("lid");
                var participant = node.getattr("participant");
                var isNodeFromMe = JidUtils.AreJidsSameUser(!string.IsNullOrEmpty(participant) ? participant : from, isLid ? Creds?.Me?.LID : Creds?.Me?.ID);
                ignoreJid = !isNodeFromMe || JidUtils.IsJidGroup(from) ? from : node.getattr("recipient");
            }

            if (!string.IsNullOrEmpty(ignoreJid) && ignoreJid != S_WHATSAPP_NET && SocketConfig.ShouldIgnoreJid(ignoreJid))
            {
                await SendMessageAckAsync(node, type == OfflineNodeTypes.Message ? NackReasons.UnhandledError : null).ConfigureAwait(false);
                return true;
            }

            if (node.getattr("offline") != null)
            {
                offlineNodeProcessor.Enqueue(type, node);
                return true;
            }

            return await ProcessNodeWithBuffer(node, identifier, exec).ConfigureAwait(false);
        }

        private async Task<bool> OnHandleAck(BinaryNode node)
        {
            // like Baileys (handleMessageAck) outside the node queue and its buffer: acks are not ordered with the other stanzas
            try
            {
                await HandleMessageAck(node).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnUnexpectedError(ex, "handling message ack");
            }
            return true;
        }

        /// <summary>
        /// Baileys <c>handleMessageAck</c>: completes the pending ack registered for the stanza (<see cref="PendingAcks"/>, by chat and id),
        /// ignores the acks of channel edits / deletes (<c>edit</c> 3 and 8, they reuse the id of the post), reports an ack carrying an
        /// <c>error</c> (the server or a device rejected the message) as a <c>messages.update</c> with status ERROR and, for a newsletter
        /// message, stores the <c>server_id</c> and reports SERVER_ACK. The phash resend is disabled like upstream (it loops).
        /// </summary>
        private async Task HandleMessageAck(BinaryNode node)
        {
            var from = node.getattr("from");
            var id = node.getattr("id");
            var serverId = node.getattr("server_id");
            var edit = node.getattr("edit");
            var isNewsletter = !string.IsNullOrEmpty(from) && JidUtils.IsJidNewsletter(from);
            var ackKey = !string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(id) ? PendingMessageAcks.Key(from, id) : null;
            PendingMessageAck? pending = null;
            if (ackKey != null) PendingAcks.TryGet(ackKey, out pending);

            var mutation = isNewsletter && (edit == "3" || edit == "8");
            if ((isNewsletter ? !mutation : string.IsNullOrEmpty(edit)) || pending?.Mutation == true)
            {
                pending?.Finish(node);
            }

            // channel mutations reuse the post id, but their ack only completes the mutation
            if (mutation || pending?.Mutation == true)
            {
                return;
            }

            var key = new MessageKey()
            {
                RemoteJid = from ?? "",
                FromMe = true,
                Id = id ?? ""
            };

            var error = node.getattr("error");
            if (error == null)
            {
                if (isNewsletter && ackKey != null && !string.IsNullOrEmpty(serverId))
                {
                    NewsletterServerIds.Set(ackKey, serverId);
                    var serverKey = key.CloneWithExtras();
                    serverKey.ServerId = serverId;
                    EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)new List<MessageUpdate>
                    {
                        new MessageUpdate
                        {
                            Key = key,
                            Update = new MessageUpdateModel { Key = serverKey, Status = WebMessageInfo.Types.Status.ServerAck },
                        },
                    });
                }
                return;
            }

            var isReachoutTimelocked = error == NackReasons.SenderReachoutTimelocked.ToString();
            if (error == ServerErrorCodes.MessageAccountRestriction)
            {
                // 463: 1:1 message missing privacy token (tctoken), usually a restricted account. Retrying would count as another
                // reach-out, so there is no retry.
                Logger.Warn(new { msgId = key.Id, from = key.RemoteJid }, "error 463: account restricted or missing tctoken for contact");
                StartTcToken463Recovery(node.getattr("from"));
            }
            else if (error == ServerErrorCodes.SmaxInvalid)
            {
                Logger.Warn(new { msgId = key.Id, from = key.RemoteJid }, "smax-invalid (479): stanza rejected by server, likely stale device session or malformed addressing");
            }
            else if (isReachoutTimelocked)
            {
                // the user is temporarily restricted: fetch the current restriction details
                try
                {
                    await FetchAccountReachoutTimelock().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warn(new { ex.Message }, "failed to fetch reachout timelock");
                }

                Logger.Warn(new { node.attrs }, "received error in ack");
            }
            else
            {
                Logger.Warn(new { node.attrs }, "received error in ack");
            }

            EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)new List<MessageUpdate>
            {
                new MessageUpdate
                {
                    Key = key,
                    Update = new MessageUpdateModel
                    {
                        Key = key,
                        Status = WebMessageInfo.Types.Status.Error,
                        MessageStubParameters = isReachoutTimelocked ? [error, AccountRestrictedText] : [error],
                    },
                },
            });
        }

        /// <summary>
        /// Baileys <c>fetchMessageHistory</c>: asks our primary device for <paramref name="count"/> messages older than the given one. The messages
        /// arrive as a history sync (<c>messaging-history.set</c> with the returned peer message id as <c>peerDataRequestSessionId</c>).
        /// </summary>
        public Task<string> FetchMessageHistory(int count, MessageKey oldestMsgKey, long oldestMsgTimestampMs)
            => placeholderResender.FetchMessageHistoryAsync(count, oldestMsgKey, oldestMsgTimestampMs);

        /// <summary>
        /// Baileys <c>requestPlaceholderResend</c>: asks our primary device for the content of a message we could not decrypt. Null when it was
        /// already requested, <c>"RESOLVED"</c> when the message arrived during the 2 s wait, else the peer message id (the <c>requestId</c> of the
        /// <c>messages.upsert</c> that carries the recovered message). Gives up after 8 s without a response.
        /// </summary>
        public Task<string?> RequestPlaceholderResend(MessageKey messageKey, WebMessageInfo? msgData = null)
            => placeholderResender.RequestAsync(messageKey, msgData);

        /// <summary>
        /// Placeholder resend for a message that arrived without payload (Baileys <c>handleMessage</c>): fire-and-forget; the cached metadata lets
        /// the response handler keep what the phone omits, and the request id is published on the stub as <c>messageStubParameters[1]</c>.
        /// </summary>
        private void StartPlaceholderResend(WebMessageInfo msg)
        {
            var key = msg.Key!;
            var cleanKey = new MessageKey { RemoteJid = key.RemoteJid, FromMe = key.FromMe, Id = key.Id };
            if (!string.IsNullOrEmpty(key.Participant)) cleanKey.Participant = key.Participant;

            // the original metadata, so the PDO response handler can preserve key fields (LID details etc.) the phone may omit
            var msgData = new WebMessageInfo { Key = key.CloneWithExtras() };
            if (msg.HasMessageTimestamp) msgData.MessageTimestamp = msg.MessageTimestamp;
            if (msg.HasPushName) msgData.PushName = msg.PushName;
            if (msg.HasParticipant) msgData.Participant = msg.Participant;
            if (msg.HasVerifiedBizName) msgData.VerifiedBizName = msg.VerifiedBizName;

            var stubKey = key.CloneWithExtras();
            _ = DetachedTask.Run(async () =>
            {
                try
                {
                    var requestId = await RequestPlaceholderResend(cleanKey, msgData).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(requestId) && requestId != PlaceholderResender.Resolved)
                    {
                        Logger.Debug(new { msgId = stubKey.Id, requestId }, "requested placeholder resend for unavailable message");
                        EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)new List<MessageUpdate>
                        {
                            new MessageUpdate
                            {
                                Key = stubKey,
                                Update = new MessageUpdateModel { Key = stubKey, MessageStubParameters = [NoMessageFoundErrorText, requestId] },
                            },
                        });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warn(new { ex.Message, msgId = stubKey.Id }, "failed to request placeholder resend for unavailable message");
                }
            });
        }

        // 463 recoveries in flight by contact jid (Baileys inFlight463Recoveries)
        private readonly HashSet<string> inFlight463Recoveries = new(StringComparer.Ordinal);

        /// <summary>
        /// Baileys 463 recovery: issues our privacy token to the contact the rejected message went to and stores the one in the response,
        /// so the next send carries a tctoken. Fire-and-forget, one per contact at a time.
        /// </summary>
        private void StartTcToken463Recovery(string? ackFrom)
        {
            if (string.IsNullOrEmpty(ackFrom)) return;
            lock (inFlight463Recoveries)
            {
                if (!inFlight463Recoveries.Add(ackFrom)) return;
            }

            _ = DetachedTask.Run(async () =>
            {
                try
                {
                    var tcStorageJid = await TcTokenUtils.ResolveTcTokenJidAsync(ackFrom, GetLidForPn).ConfigureAwait(false);
                    var issueJid = await TcTokenUtils.ResolveIssuanceJidAsync(ackFrom, ServerProps.LidTrustedTokenIssueToLid, GetLidForPn, GetPnForLid).ConfigureAwait(false);
                    var result = await IssuePrivacyTokens([issueJid], SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds()).ConfigureAwait(false);
                    await TcTokenUtils.StoreTcTokensFromIqResultAsync(result, tcStorageJid, Keys, GetLidForPn, TcTokens.Track).ConfigureAwait(false);
                    Logger.Debug(new { from = ackFrom }, "completed 463 token recovery issuance");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug(new { from = ackFrom, ex.Message }, "failed 463 token recovery issuance");
                }
                finally
                {
                    lock (inFlight463Recoveries) inFlight463Recoveries.Remove(ackFrom);
                }
            });
        }

        /// <summary>
        /// Baileys <c>handlePrivacyTokenNotification</c>: stores the <c>trusted_contact</c> tokens of a <c>privacy_token</c> notification under
        /// the sender (the <c>sender_lid</c> attribute when present, else the sender mapped to its LID).
        /// </summary>
        internal async Task HandlePrivacyTokenNotification(BinaryNode node)
        {
            var tokensNode = GetBinaryNodeChild(node, "tokens");
            if (tokensNode == null) return;

            var from = JidUtils.JidNormalizedUser(node.getattr("from"));

            // WA Web uses senderLid ?? toLid(from) for the storage key
            string? senderLid = null;
            var senderLidAttr = node.getattr("sender_lid");
            if (!string.IsNullOrEmpty(senderLidAttr))
            {
                var normalized = JidUtils.JidNormalizedUser(senderLidAttr);
                if (JidUtils.IsLidUser(normalized)) senderLid = normalized;
            }

            var fallbackJid = senderLid ?? await TcTokenUtils.ResolveTcTokenJidAsync(from, GetLidForPn).ConfigureAwait(false);
            Logger.Debug(new { from, storageJid = fallbackJid }, "processing privacy token notification");

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(node, fallbackJid, Keys, GetLidForPn, TcTokens.Track).ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>handleDevicesNotification</c>: keeps the device cache current. An update drops the user, an add / remove applies the delta
        /// to a cached list (removed devices lose their session) and a user without a cached list is left to the next usync.
        /// </summary>
        internal async Task HandleDevicesNotification(BinaryNode node)
        {
            var child = GetAllBinaryNodeChildren(node).FirstOrDefault();
            var from = JidUtils.JidNormalizedUser(node.getattr("from"));

            if (child == null)
            {
                Logger.Debug(new { from }, "devices notification missing child, skipping");
                return;
            }

            var tag = child.tag;
            var deviceHash = child.getattr("device_hash");
            var devices = GetBinaryNodeChildren(child, "device");

            if (JidUtils.AreJidsSameUser(from, Creds.Me.ID) || (!string.IsNullOrEmpty(Creds.Me.LID) && JidUtils.AreJidsSameUser(from, Creds.Me.LID)))
            {
                Logger.Info(new { deviceJids = devices.Select(d => d.getattr("jid")).ToArray() }, "got my own devices");
            }

            if (devices.Length == 0)
            {
                Logger.Debug(new { from, tag }, "no devices in notification, skipping");
                return;
            }

            var decoded = new List<DeviceNotificationEntry>();
            foreach (var d in devices)
            {
                var jid = d.getattr("jid");
                if (string.IsNullOrEmpty(jid)) continue;
                var parts = JidUtils.JidDecode(jid);
                if (parts == null)
                {
                    Logger.Debug(new { jid }, "failed to decode device jid, skipping");
                    continue;
                }

                decoded.Add(new DeviceNotificationEntry(jid, parts.User, parts.Server, parts.Device));
            }

            if (decoded.Count == 0) return;

            await UserDevices.ApplyNotificationAsync(tag, deviceHash, decoded, async jids =>
            {
                foreach (var jid in jids)
                {
                    try { await Repository.DeleteSessionAsync(jid).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Warn(new { jid, ex.Message }, "failed to delete session of removed device"); }
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>reissueTcTokenAfterIdentityChange</c> (WAWebSendTcTokenWhenDeviceIdentityChange): after a contact changed its device
        /// identity, our token is issued again at the time it was originally issued, when that is still valid. Fire-and-forget. Call it from
        /// the identity-change handling, right before the session refresh.
        /// </summary>
        internal void ReissueTcTokenAfterIdentityChange(string from)
        {
            _ = DetachedTask.Run(async () =>
            {
                try
                {
                    var normalizedJid = JidUtils.JidNormalizedUser(from);
                    var tcJid = await TcTokenUtils.ResolveTcTokenJidAsync(normalizedJid, GetLidForPn).ConfigureAwait(false);
                    var entry = await Keys.GetOneAsync(SignalKeyTypes.TcToken, tcJid).ConfigureAwait(false);
                    var senderTs = entry?.SenderTimestamp;
                    if (senderTs == null || TcTokenUtils.IsTcTokenExpired(senderTs, SocketConfig.TimeProvider)) return;

                    Logger.Debug(new { jid = normalizedJid, senderTimestamp = senderTs }, "identity changed, re-issuing tctoken");
                    var issueJid = await TcTokenUtils.ResolveIssuanceJidAsync(normalizedJid, ServerProps.LidTrustedTokenIssueToLid, GetLidForPn, GetPnForLid).ConfigureAwait(false);
                    var result = await IssuePrivacyTokens([issueJid], senderTs).ConfigureAwait(false);
                    await TcTokenUtils.StoreTcTokensFromIqResultAsync(result, tcJid, Keys, GetLidForPn, TcTokens.Track).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug(new { jid = from, ex.Message }, "failed to re-issue tctoken after identity change");
                }
            });
        }

        /// <summary>Baileys <c>ACCOUNT_RESTRICTED_TEXT</c>.</summary>
        public const string AccountRestrictedText = "Your account has been restricted";

        private async Task HandleNotification(BinaryNode node)
        {
            var remoteJid = node.attrs["from"];

            try
            {
            await processingMutex.RunAsync(remoteJid, async () =>
            {
                var msg = await ProcessNotification(node);
                if (msg != null)
                {
                    var participant = node.getattr("participant");
                    var fromMe = JidUtils.AreJidsSameUser(!string.IsNullOrWhiteSpace(participant) ? participant : remoteJid, Creds.Me.ID);
                    var child = GetAllBinaryNodeChildren(node).FirstOrDefault();
                    participant = node.attrs.TryGetValue("participant", out var participantValue) ? participantValue : GetBinaryNodeChild(child, "participant")?.attrs["jid"];
                    msg.Key = msg.Key ?? new MessageKey();
                    msg.Key.RemoteJid = remoteJid;
                    msg.Key.FromMe = fromMe;
                    msg.Key.Participant = participant; //node.getattr("participant");
                    msg.Key.Id = node.getattr("id");
                    msg.Participant = msg.Key.Participant;
                    msg.MessageTimestamp = node.getattr("t").ToUInt64();
                    await UpsertMessage(msg, MessageEventType.Append);
                }
            });
            }
            finally
            {
                await SendMessageAckAsync(node).ConfigureAwait(false);
            }
        }

        public async Task<WebMessageInfo?> ProcessNotification(BinaryNode node)
        {
            WebMessageInfo? result = default;
            var child = GetAllBinaryNodeChildren(node).FirstOrDefault();
            var nodeType = node.attrs["type"];
            var from = JidUtils.JidNormalizedUser(node.getattr("from"));

            switch (nodeType)
            {
                case "newsletter":
                    await NewsletterNotificationUtils.HandleAsync(node, EV, UpsertMessage, Logger).ConfigureAwait(false);
                    break;
                case "mex":
                    await mexNotifications.HandleAsync(node).ConfigureAwait(false);
                    break;
                case "privacy_token":
                    await HandlePrivacyTokenNotification(node).ConfigureAwait(false);
                    break;
                case "w:gp2":
                    result = new WebMessageInfo();
                    HandleGroupNotification(node, child, result);
                    break;
                case "mediaretry":
                    var @event = MediaRetryUtil.DecodeMediaRetryNode(node);
                    EV.Emit(BaileysEvents.MessagesMediaUpdate, (IReadOnlyList<MessageMediaUpdate>)new List<MessageMediaUpdate>
                    {
                        new MessageMediaUpdate(@event.Key, @event.Media?.CipherText, @event.Media?.IV, @event.Error),
                    });
                    break;
                case "encrypt":
                    await HandleEncryptNotification(node);
                    break;
                case "devices":
                    try
                    {
                        await HandleDevicesNotification(node).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Error(ex, "failed to handle devices notification");
                    }
                    break;
                case "server_sync":
                    // WA Web (WAWebHandleServerSyncNotification) marks every listed collection for sync and acks right away; the sync runs on its own.
                    // Awaiting it here held the ack, and the notification queue, for as long as a slow download lasted. Each collection syncs on its
                    // own so a slow one does not hold up the others.
                    var collections = GetBinaryNodeChildren(node, "collection")
                        .Select(c => c.getattr("name"))
                        .Where(n => !string.IsNullOrEmpty(n))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    foreach (var collection in collections)
                    {
                        var collectionName = collection!;
                        _ = DetachedTask.Run(async () =>
                        {
                            try
                            {
                                await ResyncAppState([collectionName], false).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Logger.Error(new { ex.Message, collection = collectionName }, "server_sync resync failed");
                            }
                        });
                    }
                    break;
                case "picture":
                    var setPicture = GetBinaryNodeChild(node, "set");
                    var delPicture = GetBinaryNodeChild(node, "delete");

                    // WA Web (WAWebHandleProfilePicNotification): the chat whose picture changed is the child's jid; `from` is only the sender.
                    // Without a jid the child carries a contact hash instead (not resolved here). <request> and <set_avatar> are no picture change.
                    var pictureChange = setPicture ?? delPicture;
                    if (pictureChange == null)
                    {
                        break;
                    }

                    var pictureJid = pictureChange.getattr("jid");
                    var pictureTarget = !string.IsNullOrEmpty(pictureJid) ? JidUtils.JidNormalizedUser(pictureJid)
                        : !string.IsNullOrEmpty(from) ? from
                        : pictureChange.getattr("hash") ?? "";
                    // processNode only checked the sender; the target can be a different, ignored chat
                    var contact = string.IsNullOrEmpty(pictureTarget) || SocketConfig.ShouldIgnoreJid(pictureTarget) ? null : StateReader.GetContact(pictureTarget);
                    if (contact != null)
                    {
                        contact.ImgUrl = (setPicture != null ? "changed" : "removed");
                        EV.Emit(EmitType.Update, contact);
                    }

                    if (JidUtils.IsJidGroup(from))
                    {
                        result = new WebMessageInfo();
                        var gnode = setPicture ?? delPicture;
                        result.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeIcon;

                        if (setPicture != null)
                        {
                            result.MessageStubParameters.Add(setPicture.attrs["id"]);
                        }

                        result.Participant = node.getattr("author");
                        result.Key = result.Key ?? new MessageKey();
                        result.Key.Participant = setPicture?.getattr("author");
                    }

                    break;
                case "account_sync":
                    if (child?.tag == "disappearing_mode")
                    {
                        var newDuration = child.attrs["duration"].ToUInt64();
                        var timestamp = child.attrs["t"].ToUInt64();

                        Logger.Info(new { newDuration }, "updated account disappearing mode");
                        if (Creds != null)
                        {
                            Creds.AccountSettings.DefaultDisappearingMode = Creds.AccountSettings.DefaultDisappearingMode ?? new BaileysCSharp.Core.Auth.DisappearingMode();
                            Creds.AccountSettings.DefaultDisappearingMode.EphemeralExpiration = newDuration;
                            Creds.AccountSettings.DefaultDisappearingMode.EphemeralSettingTimestamp = timestamp;
                            EV.Emit(EmitType.Update, Creds);
                        }
                    }
                    else if (child?.tag == "blocklist")
                    {
                        BlocklistUtils.EmitBlocklistNotification(child, EV);
                    }
                    break;
                case "companion_reg_refresh":
                    // handled by the connection layer (CB:notification,type:companion_reg_refresh); only the ack is ours
                    break;
                case "link_code_companion_reg":
                    // pairing-code login: the primary device entered our code (Baileys link_code_companion_reg)
                    var finish = PairingCodeUtils.BuildCompanionFinish(Creds, node, GenerateMessageTag());
                    Creds.AdvSecretKey = finish.AdvSecretKey;
                    await QueryAsync(finish.Stanza).ConfigureAwait(false);
                    Creds.Registered = true;
                    EV.Emit(EmitType.Update, Creds);
                    break;

                case "status":
                    var newStatus = GetBinaryNodeChildString(node, "set");
                    contact = StateReader.GetContact(from);
                    if (contact != null)
                    {
                        contact.Status = newStatus;
                        EV.Emit(EmitType.Update, contact);
                    }
                    break;

                default:
                    // unknown types (business, contacts, ...) are ignored silently, as Baileys does
                    Logger.Debug(new { nodeType }, "ignoring notification of unhandled type");

                    break;
            }

            return result;
        }

        /// <summary>Stanza ids of pre-key-low notifications being handled (Baileys <c>inFlightPreKeyLow</c>): a redelivered notification must not start a second upload.</summary>
        private readonly HashSet<string> inFlightPreKeyLow = new();

        private async Task HandleEncryptNotification(BinaryNode node)
        {
            var from = node.attrs["from"];
            if (from == S_WHATSAPP_NET)
            {
                node.attrs.TryGetValue("id", out var stanzaId);
                if (!string.IsNullOrEmpty(stanzaId))
                {
                    lock (inFlightPreKeyLow)
                    {
                        if (inFlightPreKeyLow.Contains(stanzaId))
                        {
                            return;
                        }
                    }
                }

                // WA Web (WAWebHandlePreKeyLow) only refills one-time pre-keys when <count> is present
                var countChild = GetBinaryNodeChild(node, "count");
                if (countChild == null)
                {
                    Logger.Debug(new { node }, "encrypt notification without <count>, nothing to upload");
                    return;
                }

                // WA Web uploads on any <count> without reading the value: the server decides when the pool is low
                Logger.Debug(new { count = countChild.getattr("value") }, "recv pre-key count, uploading pre-keys");
                if (!string.IsNullOrEmpty(stanzaId))
                {
                    lock (inFlightPreKeyLow) inFlightPreKeyLow.Add(stanzaId);
                }

                // a full batch takes a while to generate and upload: run it outside the notification lock so other
                // notifications, and the ack of this one, do not wait for it
                _ = DetachedTask.Run(async () =>
                {
                    try
                    {
                        await UploadPreKeys(INITIAL_PREKEY_COUNT).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Error(new { ex.Message, stanzaId }, "pre-key low upload failed");
                    }
                    finally
                    {
                        if (!string.IsNullOrEmpty(stanzaId))
                        {
                            lock (inFlightPreKeyLow) inFlightPreKeyLow.Remove(stanzaId);
                        }
                    }
                });
            }
            else
            {
                var result = await HandleIdentityChange(node).ConfigureAwait(false);
                if (result.Action == IdentityChangeAction.NoIdentityNode)
                {
                    Logger.Info(new { node }, "unknown encrypt notification");
                }
            }
        }

        /// <summary>Per-jid debounce of identity-change session refreshes (Baileys <c>identityAssertDebounce</c>).</summary>
        private readonly IdentityDebounceCache identityAssertDebounce;

        /// <summary>Jids whose identity-change session refresh is running (Baileys <c>inFlightIdentityRefreshes</c>).</summary>
        private readonly HashSet<string> inFlightIdentityRefreshes = new(StringComparer.Ordinal);

        /// <summary>
        /// Baileys <c>handleIdentityChange</c> as used by <c>handleEncryptNotification</c>: a contact's identity changed, so its session is
        /// re-established (unless self, companion device, debounced, no session or offline). Before the refresh our privacy token is re-issued.
        /// </summary>
        internal Task<IdentityChangeResult> HandleIdentityChange(BinaryNode node)
        {
            return IdentityChangeHandler.HandleAsync(node, new IdentityChangeContext
            {
                MeId = Creds.Me?.ID,
                MeLid = Creds.Me?.LID,
                ValidateSession = jid => Repository.ValidateSessionAsync(jid),
                AssertSessions = (jids, force) => AssertSessions(jids.ToList(), force),
                DebounceCache = identityAssertDebounce,
                InFlightRefreshes = inFlightIdentityRefreshes,
                Logger = Logger,
                OnBeforeSessionRefresh = ReissueTcTokenAfterIdentityChange,
            });
        }


        /// <summary>
        /// Baileys <c>updateMediaMessage</c> (messages-send.ts): asks the phone to re-upload the media of <paramref name="message"/> (expired
        /// <c>directPath</c>) and stores the new direct path and url on the message. Throws the <see cref="Boom"/> of a failed re-upload.
        /// </summary>
        public async Task<WebMessageInfo> UpdateMediaMessage(WebMessageInfo message, CancellationToken ct = default)
        {
            var content = MediaRetryUtil.AssertMediaContent(message.Message);
            var mediaKey = content.MediaKey;
            var node = MediaRetryUtil.EncryptMediaRetryRequest(message.Key, mediaKey, Creds.Me.ID);

            // subscribe before sending so the reply cannot be missed
            var waiter = EV.WaitForEvent(BaileysEvents.MessagesMediaUpdate, updates => updates.Any(u => u.Key.Id == message.Key.Id),
                TimeSpan.FromMilliseconds(SocketConfig.DefaultQueryTimeoutMs), ct);
            await SendNodeAsync(node, ct).ConfigureAwait(false);

            IReadOnlyList<MessageMediaUpdate> updates;
            try
            {
                updates = await waiter.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new Boom("Timed out waiting for the media re-upload", new BoomData(408));
            }

            var result = updates.First(u => u.Key.Id == message.Key.Id);
            if (result.Error != null)
            {
                throw result.Error;
            }

            var media = MediaRetryUtil.DecryptMediaRetryData(result.Ciphertext!, result.Iv!, mediaKey, result.Key.Id);
            if (media.Result != MediaRetryNotification.Types.ResultType.Success)
            {
                throw new Boom($"Media re-upload failed by device ({media.Result})", new BoomData(MediaMessageUtil.GetStatusCodeForMediaRetry(((int)media.Result).ToString())));
            }

            content.SetDirectPath(media.DirectPath, MediaMessageUtil.GetUrlFromDirectPath(media.DirectPath));
            Logger.Debug(new { media.DirectPath, key = result.Key }, "media update successful");

            EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)new List<MessageUpdate>
            {
                new MessageUpdate
                {
                    Key = message.Key,
                    Update = new MessageUpdateModel { Key = message.Key, Message = message.Message },
                },
            });

            return message;
        }

        /// <summary>
        /// Baileys <c>handleGroupNotification</c> (messages-recv.ts): turns a <c>w:gp2</c> notification child into the stub message. Participants
        /// are carried as JSON objects (<c>id</c>, <c>phoneNumber</c>, <c>lid</c>, <c>username</c>, <c>admin</c>) in the stub parameters, and join requests
        /// as <c>{lid, pn}</c>.
        /// </summary>
        private void HandleGroupNotification(BinaryNode fullNode, BinaryNode child, WebMessageInfo msg)
        {
            var actingParticipantLid = fullNode.getattr("participant");
            var actingParticipantPn = fullNode.getattr("participant_pn");
            var actingParticipantUsername = fullNode.getattr("participant_username");

            var participantChild = GetBinaryNodeChild(child, "participant");
            var affectedParticipantLid = participantChild?.getattr("jid") ?? actingParticipantLid;
            var affectedParticipantPn = participantChild?.getattr("phone_number") ?? actingParticipantPn;

            switch (child.tag)
            {
                case "create":
                    var metadata = GroupUtils.ExtractGroupMetadata(child);
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupCreate;
                    msg.MessageStubParameters.Add(metadata.Subject);
                    msg.Key = new MessageKey()
                    {
                        Participant = metadata.Owner,
                        ParticipantAlt = metadata.OwnerPn,
                    };

                    var chat = new ChatModel()
                    {
                        ID = metadata.ID,
                        Name = metadata.Subject ?? "",
                        ConversationTimestamp = metadata.Creation,
                    };

                    metadata.Author = actingParticipantLid;
                    metadata.AuthorPn = actingParticipantPn;
                    metadata.AuthorUsername = actingParticipantUsername;

                    EV.Emit(EmitType.Upsert, chat);
                    EV.Emit(EmitType.Upsert, metadata);

                    break;
                case "ephemeral":
                case "not_ephemeral":
                    msg.Message = new Message()
                    {
                        ProtocolMessage = new Message.Types.ProtocolMessage()
                        {
                            Type = Message.Types.ProtocolMessage.Types.Type.EphemeralSetting,
                            EphemeralExpiration = child.getattr("expiration").ToUInt32(),
                        }
                    };
                    break;
                case "modify":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupParticipantChangeNumber;
                    msg.MessageStubParameters.AddRange(GetBinaryNodeChildren(child, "participant").Select(p => p.getattr("jid") ?? ""));
                    break;
                case "promote":
                case "demote":
                case "remove":
                case "add":
                case "leave":
                    var stubType = $"GroupParticipant{CultureInfo.InvariantCulture.TextInfo.ToTitleCase(child.tag)}";
                    msg.MessageStubType = System.Enum.Parse<WebMessageInfo.Types.StubType>(stubType);
                    var participants = GroupUtils.ParseParticipants(child);
                    if (participants.Count == 1 && child.tag == "remove"
                        // if recv. "remove" message and sender removed themselves mark as left
                        && (JidUtils.AreJidsSameUser(participants[0].ID, actingParticipantLid) || JidUtils.AreJidsSameUser(participants[0].ID, actingParticipantPn)))
                    {
                        msg.MessageStubType = WebMessageInfo.Types.StubType.GroupParticipantLeave;
                    }
                    msg.MessageStubParameters.AddRange(participants.Select(GroupUtils.SerializeParticipant));
                    break;
                case "subject":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeSubject;
                    msg.MessageStubParameters.Add(child.attrs["subject"]);
                    break;
                case "description":
                    var description = GetBinaryNodeChildString(child, "body");
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeDescription;
                    if (!string.IsNullOrEmpty(description)) msg.MessageStubParameters.Add(description);
                    break;
                case "announcement":
                case "not_announcement":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeAnnounce;
                    msg.MessageStubParameters.Add((child.tag == "announcement") ? "on" : "off");
                    break;
                case "locked":
                case "unlocked":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeRestrict;
                    msg.MessageStubParameters.Add((child.tag == "locked") ? "on" : "off");
                    break;
                case "invite":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupChangeInviteLink;
                    msg.MessageStubParameters.Add(child.attrs["code"]);
                    break;
                case "member_add_mode":
                    var addMode = child.content as byte[];
                    if (addMode != null)
                    {
                        msg.MessageStubType = WebMessageInfo.Types.StubType.GroupMemberAddMode;
                        msg.MessageStubParameters.Add(Encoding.UTF8.GetString(addMode));
                    }
                    break;
                case "membership_approval_mode":
                    var approvalMode = GetBinaryNodeChild(child, "group_join");
                    if (approvalMode != null)
                    {
                        msg.MessageStubType = WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalMode;
                        msg.MessageStubParameters.Add(approvalMode.attrs["state"]);

                    }
                    break;
                case "created_membership_requests":
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalRequestNonAdminAdd;
                    msg.MessageStubParameters.Add(GroupUtils.SerializeJoinRequestParticipant(affectedParticipantLid, affectedParticipantPn));
                    msg.MessageStubParameters.Add("created");
                    msg.MessageStubParameters.Add(child.getattr("request_method") ?? "");
                    break;
                case "revoked_membership_requests":
                    var isDenied = JidUtils.AreJidsSameUser(affectedParticipantLid, actingParticipantLid);
                    msg.MessageStubType = WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalRequestNonAdminAdd;
                    msg.MessageStubParameters.Add(GroupUtils.SerializeJoinRequestParticipant(affectedParticipantLid, affectedParticipantPn));
                    msg.MessageStubParameters.Add(isDenied ? "revoked" : "rejected");
                    break;
            }

            // WA Web (WAWebHandleGroupNotification) reads `notify` on every w:gp2 notification as the author's push name; for a join
            // request that is the only name the requester comes with. Only set on notifications that become a message (#3070).
            var notify = fullNode.getattr("notify");
            if (!string.IsNullOrEmpty(notify) && (msg.MessageStubType != 0 || msg.Message != null))
            {
                msg.PushName = notify;
            }
        }


        private async Task HandleReceipt(BinaryNode node)
        {
            var isLid = node.getattr("from")?.Contains("lid") ?? false;
            var participant = node.getattr("participant");
            var from = node.getattr("from");
            var recipient = node.getattr("recipient");
            var isNodeFromMe = JidUtils.AreJidsSameUser(participant ?? from, isLid ? Creds.Me.LID : Creds.Me.ID);
            // Baileys: remoteJid may be undefined (a receipt from our own account without a recipient); a proto string cannot be null, so the key carries ""
            var remoteJid = (!isNodeFromMe || JidUtils.IsJidGroup(from) || JidUtils.IsJidNewsletter(from)) ? from : recipient;

            var key = new MessageKey()
            {
                RemoteJid = remoteJid ?? "",
                // Baileys: fromMe = !recipient || ((type is retry|sender) && isNodeFromMe)
                FromMe = string.IsNullOrEmpty(recipient) || ((node.getattr("type") == "retry" || node.getattr("type") == "sender") && isNodeFromMe),
                Id = node.attrs["id"]
            };
            // Baileys: the key names the participant that sent the receipt (a device of a group member), which a retry resend needs
            if (!string.IsNullOrEmpty(participant))
            {
                key.Participant = participant;
            }

            List<string> ids = new List<string>() { node.attrs["id"] };
            if (node.content is BinaryNode[] content)
            {
                var items = GetBinaryNodeChildren(content[0], "item");
                foreach (var item in items)
                {
                    ids.Add(item.attrs["id"]);
                }
            }

            Func<Task>? resend = null;
            try
            {
            await processingMutex.RunAsync(string.IsNullOrEmpty(remoteJid) ? "__no-chat__" : remoteJid, async () =>
            {
                var status = GetStatusFromReceiptType(node.getattr("type"));

                // basically, we only want to know when a message from us has been delivered to/read by the other person
                // or another device of ours has read some messages
                if (status > WebMessageInfo.Types.Status.DeliveryAck || !isNodeFromMe)
                {
                    // the receipt time, only when it is a positive integer (a malformed or missing t must not throw or emit garbage)
                    long? receiptTime = long.TryParse(node.getattr("t"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedT) && parsedT > 0 ? parsedT : null;

                    if (JidUtils.IsJidGroup(remoteJid) || JidUtils.IsJidStatusBroadcast(remoteJid))
                    {
                        if (!string.IsNullOrEmpty(participant) && receiptTime != null)
                        {
                            EmitMessageReceiptUpdates(ids, key, participant, status, receiptTime.Value);
                        }
                    }
                    else
                    {
                        // the receipt time is not the message's send time, so it goes in a receipt update rather than over messageTimestamp
                        var updates = new List<MessageUpdate>();
                        foreach (var id in ids)
                        {
                            var updateKey = key.CloneWithExtras();
                            updateKey.Id = id;
                            var update = new MessageUpdate
                            {
                                Key = updateKey,
                                Update = new MessageUpdateModel { Key = updateKey, Status = status },
                            };

                            // legacy consumers (EV.Message.Update) receive the complete message when the store has it
                            var stored = StateReader.GetMessage(id);
                            if (stored != null)
                            {
                                var model = stored.ToMessageInfo();
                                if (model.Status != status)
                                {
                                    model.Status = status;
                                    update.Snapshot = model;
                                }
                            }
                            updates.Add(update);
                        }
                        EV.Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)updates);

                        if (receiptTime != null && from != null)
                        {
                            EmitMessageReceiptUpdates(ids, key, from, status, receiptTime.Value);
                        }
                    }
                }

                if (node.getattr("type") == "retry")
                {
                    // correctly set who is asking for the retry
                    key.Participant = !string.IsNullOrEmpty(key.Participant) ? key.Participant : from;
                    var retryNode = GetBinaryNodeChild(node, "retry");
                    if (!key.FromMe)
                    {
                        Logger.Info(new { node.attrs, key }, "recv retry for not fromMe message");
                    }
                    else if (!string.IsNullOrEmpty(key.Participant))
                    {
                        var acceptedIds = AcceptRetryIds(ids, key.Participant);
                        if (acceptedIds.Count > 0)
                        {
                            Logger.Debug(new { node.attrs, key, ids = acceptedIds }, "recv retry request");
                            // re-sending involves network round trips: run it after the per-JID lock is released
                            resend = () => SendMessagesAgain(key, acceptedIds, retryNode, node);
                        }
                        else
                        {
                            Logger.Info(new { node.attrs, key }, "will not send message again, as sent too many times");
                        }
                    }
                }
            });

            if (resend != null)
            {
                try
                {
                    await resend().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error(new { node.attrs, key, ex.Message, stack = ex.StackTrace }, "error in sending message again");
                }
            }
            }
            finally
            {
                await SendMessageAckAsync(node).ConfigureAwait(false);
            }
        }

        /// <summary>Emits <c>message-receipt.update</c> for each id: <paramref name="userJid"/> got (delivered), read or played the message at <paramref name="time"/>.</summary>
        private void EmitMessageReceiptUpdates(IEnumerable<string> ids, MessageKey key, string userJid, WebMessageInfo.Types.Status status, long time)
        {
            var normalizedUser = JidUtils.JidNormalizedUser(userJid);
            var updates = new List<MessageReceiptUpdate>();
            foreach (var id in ids)
            {
                var updateKey = key.CloneWithExtras();
                updateKey.Id = id;
                var receipt = new UserReceipt { UserJid = normalizedUser };
                switch (status)
                {
                    case WebMessageInfo.Types.Status.DeliveryAck:
                        receipt.ReceiptTimestamp = time;
                        break;
                    case WebMessageInfo.Types.Status.Read:
                        receipt.ReadTimestamp = time;
                        break;
                    case WebMessageInfo.Types.Status.Played:
                        receipt.PlayedTimestamp = time;
                        break;
                    default:
                        // other receipt types (server ack, ...) carry no per-user timestamp
                        return;
                }
                updates.Add(new MessageReceiptUpdate(updateKey, receipt) { Status = status });
            }

            if (updates.Count > 0)
            {
                EV.Emit(BaileysEvents.MessageReceiptUpdate, (IReadOnlyList<MessageReceiptUpdate>)updates);
            }
        }

        private WebMessageInfo.Types.Status GetStatusFromReceiptType(string? type)
        {
            if (type == null)
            {
                return WebMessageInfo.Types.Status.DeliveryAck;
            }
            type = type.ToLower();
            Dictionary<string, WebMessageInfo.Types.Status> enumDictionary = new Dictionary<string, WebMessageInfo.Types.Status>();
            foreach (var name in Enum.GetNames(typeof(WebMessageInfo.Types.Status)))
            {
                enumDictionary.Add(name.ToLower(), (WebMessageInfo.Types.Status)Enum.Parse(typeof(WebMessageInfo.Types.Status), name));
            }
            if (enumDictionary.TryGetValue(type, out var value))
            {
                return value;
            }
            return WebMessageInfo.Types.Status.DeliveryAck;
        }

        /// <summary>
        /// Baileys <c>sendMessagesAgain</c>: answers a retry receipt by re-sending the messages (from the recent-message cache, then
        /// <see cref="SocketConfig.GetMessage"/>) to the device that asked, after making sure we have a usable session with it.
        /// </summary>
        /// <summary>Bundles being imported or imported by this socket (newest 256), so a redelivered bundle is not imported twice automatically.</summary>
        private readonly Dictionary<string, object> importedGroupHistoryBundles = new(StringComparer.Ordinal);
        private readonly Queue<string> importedGroupHistoryOrder = new();

        /// <summary>The HTTP client bundle downloads use; null is the shared media client. A test seam.</summary>
        protected virtual HttpClient? GroupHistoryHttpClient => null;

        /// <summary>
        /// Baileys <c>importGroupHistoryBundle</c>: downloads a received MessageHistoryBundle, decodes it and emits its messages with
        /// <c>messaging-history.set</c>. Each message carries <c>GroupHistoryIndividualMessageInfo.BundleMessageKey</c> = the bundle's key.
        /// Follows WAWebGroupHistoryUtils.isValidHistoryBundleToProcess: the bundle must come from someone else in a group, list me in
        /// <c>historyReceivers</c>, and be at most 14 days old. Returns the imported messages.
        /// </summary>
        public async Task<List<WebMessageInfo>> ImportGroupHistoryBundle(WebMessageInfo message)
        {
            var bundle = MessageUtil.NormalizeMessageContent(message.Message)?.MessageHistoryBundle;
            if (bundle == null)
            {
                throw new Boom("message is not a group history bundle", new BoomData(400));
            }

            var groupJid = message.Key?.RemoteJid;
            if (string.IsNullOrEmpty(groupJid) || !JidUtils.IsJidGroup(groupJid) || message.Key!.FromMe)
            {
                throw new Boom("only bundles received from others in a group can be imported", new BoomData(400));
            }

            var meId = Creds.Me.ID;
            var meLid = Creds.Me.LID;
            if (!GroupHistoryUtil.IsGroupHistoryReceiver(bundle.MessageHistoryMetadata, [meId, meLid]))
            {
                throw new Boom("this bundle is not addressed to me", new BoomData(403));
            }

            // WAWebGroupHistoryUtils.isGroupHistoryBundleExpired: a bundle without a timestamp counts as expired
            var sentAt = message.HasMessageTimestamp ? (long)message.MessageTimestamp : 0;
            if (!(sentAt > 0) || sentAt + GroupHistoryUtil.GroupHistoryBundleTimeLimitSeconds < SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds())
            {
                throw new Boom("group history bundle expired", new BoomData(410));
            }

            var history = await GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, new MediaDownloadOptions { Host = MediaHost }, GroupHistoryHttpClient).ConfigureAwait(false);
            var messages = GroupHistoryUtil.ProcessGroupHistoryBundle(message, history, meId, meLid, SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds());
            // imported messages skip ProcessMessage, so their secrets (poll votes, edits, ...) are stored here
            MessageSecretStore.RememberMessages(messages);
            Logger.Info(new { bundle = message.Key.Id, group = groupJid, count = messages.Count }, "imported group history bundle");
            if (messages.Count > 0)
            {
                EV.Emit(BaileysEvents.MessagingHistorySet, new MessageHistoryModel([], [], messages, false));
            }

            return messages;
        }

        /// <summary>Marks a bundle as being imported; false when it already is or was.</summary>
        private bool TryMarkGroupHistoryImport(string dedupeKey, object attempt)
        {
            lock (importedGroupHistoryBundles)
            {
                if (importedGroupHistoryBundles.ContainsKey(dedupeKey))
                {
                    return false;
                }

                importedGroupHistoryBundles[dedupeKey] = attempt;
                importedGroupHistoryOrder.Enqueue(dedupeKey);
                while (importedGroupHistoryOrder.Count > 256)
                {
                    importedGroupHistoryBundles.Remove(importedGroupHistoryOrder.Dequeue());
                }

                return true;
            }
        }

        private void MaybeAutoImportGroupHistory(WebMessageInfo msg)
        {
            var bundle = MessageUtil.NormalizeMessageContent(msg.Message)?.MessageHistoryBundle;
            var bundleId = msg.Key?.Id;
            if (!SocketConfig.AutoImportGroupHistory || bundle == null || msg.Key!.FromMe || string.IsNullOrEmpty(bundleId))
            {
                return;
            }

            if (!GroupHistoryUtil.IsGroupHistoryReceiver(bundle.MessageHistoryMetadata, [Creds.Me.ID, Creds.Me.LID]))
            {
                return;
            }

            var dedupeKey = $"{msg.Key.RemoteJid}:{bundleId}";
            // marked before the import so a concurrent redelivery is skipped; a failed import is unmarked so it can be retried
            // each attempt has its own marker, so a failing attempt never unmarks a newer one for the same bundle
            var attempt = new object();
            if (!TryMarkGroupHistoryImport(dedupeKey, attempt))
            {
                return;
            }

            _ = DetachedTask.Run(async () =>
            {
                try
                {
                    await ImportGroupHistoryBundle(msg).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (importedGroupHistoryBundles)
                    {
                        if (importedGroupHistoryBundles.TryGetValue(dedupeKey, out var current) && ReferenceEquals(current, attempt))
                        {
                            importedGroupHistoryBundles.Remove(dedupeKey);
                        }
                    }

                    Logger.Error(new { ex.Message, msgId = bundleId }, "autoImportGroupHistory failed");
                }
            });
        }

        /// <summary>Whether a retry requester may get a history bundle again: one of its receivers, or me.</summary>
        private async Task<bool> IsAllowedGroupHistoryRetry(Message.Types.MessageHistoryBundle bundle, string requester)
        {
            var meId = Creds.Me.ID;
            var meLid = Creds.Me.LID;
            if (JidUtils.AreJidsSameUser(requester, meId) || (!string.IsNullOrEmpty(meLid) && JidUtils.AreJidsSameUser(requester, meLid)))
            {
                return true;
            }

            var user = JidUtils.JidNormalizedUser(requester);
            if (GroupHistoryUtil.IsGroupHistoryReceiver(bundle.MessageHistoryMetadata, [user]))
            {
                return true;
            }

            // receivers are named in the group's addressing, the retry may come in the other one
            try
            {
                var alternate = JidUtils.IsLidUser(user)
                    ? await Repository.LidMapping.GetPnForLidAsync(user).ConfigureAwait(false)
                    : await Repository.LidMapping.GetLidForPnAsync(user).ConfigureAwait(false);
                return GroupHistoryUtil.IsGroupHistoryReceiver(bundle.MessageHistoryMetadata, [alternate]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { ex.Message, requester }, "failed to map history bundle retry requester");
                return false;
            }
        }

        /// <summary>
        /// Checks and charges the resend budget once per id of a retry receipt and returns the ids that may be resent. Each id has its own
        /// budget, so an exhausted first id of a batched receipt does not block the others (#3084).
        /// </summary>
        private List<string> AcceptRetryIds(List<string> ids, string participant)
        {
            var accepted = new List<string>();
            foreach (var id in ids)
            {
                if (!string.IsNullOrEmpty(id) && RetryManager.WillSendMessageAgain(id, participant))
                {
                    RetryManager.UpdateSendMessageAgainCount(id, participant);
                    accepted.Add(id);
                }
            }

            return accepted;
        }

        /// <summary>Resends the messages of <paramref name="ids"/>, which <see cref="AcceptRetryIds"/> already checked and charged.</summary>
        private async Task SendMessagesAgain(MessageKey key, List<string> ids, BinaryNode? retryNode, BinaryNode receiptNode)
        {
            var remoteJid = key.RemoteJid;
            var participant = !string.IsNullOrWhiteSpace(key.Participant) ? key.Participant : remoteJid;

            var retryCount = int.TryParse(retryNode?.getattr("count"), out var parsedCount) && parsedCount > 0 ? parsedCount : 1;
            var msgId = ids[0];

            var msgs = new List<Message?>();
            // ids of messages sent as a group status: their resend carries the group status flag again (addons are not wrapped, so the flag is kept)
            var groupStatusIds = new HashSet<string>(StringComparer.Ordinal);
            var deniedBundle = false;
            foreach (var id in ids)
            {
                Message? msg = null;
                if (SocketConfig.EnableRecentMessageCache)
                {
                    var cached = RetryManager.GetRecentMessage(remoteJid, id);
                    if (cached != null)
                    {
                        msg = cached.Message;
                        if (cached.GroupStatus)
                        {
                            groupStatusIds.Add(id);
                        }
                        Logger.Debug(new { jid = remoteJid, id }, "found message in retry cache");
                        RetryManager.MarkRetrySuccess(id);
                    }
                }

                if (msg == null)
                {
                    // the application supplies the messages (SocketConfig.GetMessage, Baileys getMessage)
                    msg = await SocketConfig.GetMessage(new MessageKey { RemoteJid = remoteJid, FromMe = true, Id = id, Participant = key.Participant }, CancellationToken.None).ConfigureAwait(false);
                    if (msg != null)
                    {
                        Logger.Debug(new { jid = remoteJid, id }, "found message via getMessage");
                        RetryManager.MarkRetrySuccess(id);
                    }
                }
                if (msg != null && RetryManager.IsGroupStatusMessage(remoteJid, id))
                {
                    groupStatusIds.Add(id);
                }

                // a bundle only ever goes pairwise to its receivers and my devices; refuse others before any session work
                var historyBundle = msg != null ? MessageUtil.NormalizeMessageContent(msg)?.MessageHistoryBundle : null;
                if (historyBundle != null && !await IsAllowedGroupHistoryRetry(historyBundle, participant).ConfigureAwait(false))
                {
                    Logger.Warn(new { jid = remoteJid, id, participant }, "ignoring history bundle retry from a non-receiver");
                    msg = null;
                    deniedBundle = true;
                }

                msgs.Add(msg);
            }

            // a denied bundle must not reset the requester's session or the group's sender-key markers
            if (deniedBundle && !msgs.Any(m => m != null))
            {
                return;
            }

            // if it's the primary jid sending the request
            // just re-send the message to everyone
            // prevents the first message decryption failure
            var sendToAll = (JidUtils.JidDecode(participant)?.Device ?? 0) == 0;

            var injectedFromBundle = false;
            var bundle = SignalUtils.ExtractE2ESessionFromRetryReceipt(receiptNode);
            if (bundle != null)
            {
                try
                {
                    await Repository.InjectE2ESessionAsync(participant, bundle).ConfigureAwait(false);
                    injectedFromBundle = true;
                    Logger.Debug(new { participant, retryCount }, "injected session from retry receipt key bundle");
                }
                catch (Exception ex)
                {
                    Logger.Warn(new { ex.Message, participant }, "failed to inject session from retry receipt");
                }
            }

            if (!injectedFromBundle && GetBinaryNodeChildBuffer(receiptNode, "registration") != null)
            {
                var receivedRegId = GetBinaryNodeChildUInt(receiptNode, "registration", 4);
                var info = await Repository.GetSessionInfoAsync(participant).ConfigureAwait(false);
                if (info is { } existing && existing.RegistrationId != 0 && existing.RegistrationId != receivedRegId)
                {
                    Logger.Info(new { participant, stored = existing.RegistrationId, received = receivedRegId }, "reg id mismatch on retry without bundle, deleting session");
                    await Repository.DeleteSessionAsync(participant).ConfigureAwait(false);
                }
            }

            const int baseKeyCheckRetry = 2;
            var sessionAddress = new ProtocolAddress(participant).ToString();
            if (!string.IsNullOrEmpty(msgId) && SocketConfig.EnableRecentMessageCache)
            {
                var info = await Repository.GetSessionInfoAsync(participant).ConfigureAwait(false);
                if (info is { } current)
                {
                    if (retryCount == baseKeyCheckRetry)
                    {
                        RetryManager.SaveBaseKey(sessionAddress, msgId, current.BaseKey);
                    }
                    else if (retryCount > baseKeyCheckRetry)
                    {
                        if (RetryManager.HasSameBaseKey(sessionAddress, msgId, current.BaseKey))
                        {
                            Logger.Warn(new { participant, retryCount }, "base key collision on retry, forcing fresh session");
                            await Repository.DeleteSessionAsync(participant, SessionScope.Default).ConfigureAwait(false);
                        }
                        RetryManager.DeleteBaseKey(sessionAddress, msgId);
                    }
                }
            }

            var shouldRecreateSession = false;
            var recreateReason = "";
            if (SocketConfig.EnableAutoSessionRecreation && SocketConfig.EnableRecentMessageCache && retryCount > 1 && !injectedFromBundle)
            {
                try
                {
                    var hasSession = await Repository.ValidateSessionAsync(participant).ConfigureAwait(false);
                    // keyed by the canonical (LID) signal address, like the outgoing side
                    var retrySessionKey = new ProtocolAddress(await CanonicalSessionJidAsync(participant).ConfigureAwait(false)).ToString();
                    var decision = RetryManager.ShouldRecreateSession(retrySessionKey, hasSession, MessageRetryManager.ParseRetryErrorCode(retryNode?.getattr("error")));
                    shouldRecreateSession = decision.Recreate;
                    recreateReason = decision.Reason;
                    if (shouldRecreateSession)
                    {
                        Logger.Debug(new { participant, retryCount, reason = recreateReason }, "recreating session for outgoing retry");
                        await Repository.DeleteSessionAsync(participant, SessionScope.Default).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(new { ex.Message, participant }, "failed to check session recreation for outgoing retry");
                }
            }

            if (!injectedFromBundle)
            {
                await AssertSessions([participant], true).ConfigureAwait(false);
            }

            if (JidUtils.IsJidGroup(remoteJid))
            {
                await ResetGroupSenderKeyMemory(remoteJid).ConfigureAwait(false);
            }
            Logger.Debug(new { participant, sendToAll, shouldRecreateSession, recreateReason, injectedFromBundle }, "prepared session for retry resend");

            for (int i = 0; i < msgs.Count; i++)
            {
                var msg = msgs[i];
                if (msg != null)
                {
                    var msgRelayOpts = new MessageRelayOptions()
                    {
                        MessageID = ids[i]
                    };

                    if (groupStatusIds.Contains(ids[i]))
                    {
                        msgRelayOpts.GroupStatus = true;
                    }

                    if (MessageUtil.NormalizeMessageContent(msg)?.MessageHistoryBundle != null)
                    {
                        // receivers were checked above; a bundle is resent to the requesting device only
                        msgRelayOpts.Participant = new MessageParticipant()
                        {
                            Jid = participant,
                            Count = Convert.ToUInt64(retryNode?.getattr("count") ?? "1"),
                        };
                    }
                    else if (sendToAll)
                    {
                        msgRelayOpts.UseUserDevicesCache = false;
                    }
                    else
                    {
                        msgRelayOpts.Participant = new MessageParticipant()
                        {
                            Jid = participant,
                            Count = Convert.ToUInt64(retryNode?.getattr("count") ?? "1"),
                        };
                    }

                    await RelayMessage(remoteJid, msg, msgRelayOpts).ConfigureAwait(false);
                }
                else
                {
                    Logger.Debug(new { jid = key.RemoteJid, id = ids[i] }, "recv retry request, but message not available");
                }
            }
        }

        /// <summary>Baileys <c>callOfferCache</c>: offers of calls in progress, 5 minute TTL.</summary>
        private CallOfferCache? callOffers;
        private CallOfferCache CallOffers => callOffers ??= SocketConfig.CallOfferCache ?? new CallOfferCache(SocketConfig.TimeProvider);

        /// <summary>
        /// Baileys <c>handleCall</c>: turns a <c>call</c> stanza into a <see cref="WaCallEvent"/> (emitted as the <c>call</c> event) and acks it.
        /// Errors are logged, never thrown; the ack is always sent.
        /// </summary>
        private async Task HandleCall(BinaryNode node)
        {
            try
            {
                // call events for one call are cached and emitted in arrival order, even when an offer awaits its mapping write
                var callId = GetAllBinaryNodeChildren(node).FirstOrDefault()?.getattr("call-id") ?? "";
                await callLocks.RunAsync(callId, async () =>
                {
                    var call = CallUtils.ParseCallNode(node, CallOffers, SocketConfig.TimeProvider.GetUtcNow());
                    await ResolveCallerAsync(node, call).ConfigureAwait(false);
                    EV.Emit(BaileysEvents.Call, new[] { call });
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error(new { ex.Message, node = node.ToString() }, "error in handling call");
            }
            finally
            {
                await SendMessageAckAsync(node).ConfigureAwait(false);
            }
        }

        private readonly ProcessingMutex callLocks = new ProcessingMutex();

        /// <summary>
        /// Baileys handleCall, LID part: an offer from a LID caller that names its phone number stores the LID/PN mapping and moves the PN
        /// sessions to the LID (together, like a message envelope, under the LID migration lock) so a later LID-addressed message still finds
        /// the PN session; the migration is idempotent and runs on every offer so a failed one is retried. Any other call stanza without a
        /// <c>caller_pn</c> resolves it from the stored mapping.
        /// </summary>
        private async Task ResolveCallerAsync(BinaryNode node, WaCallEvent call)
        {
            var creatorLidUser = CallUtils.GetCreatorLidUser(node);
            if (creatorLidUser == null) return;

            if (call.Status == WaCallStatus.Offer)
            {
                var callerPn = call.CallerPn;
                var callerPnUser = !string.IsNullOrEmpty(callerPn) && (JidUtils.IsPnUser(callerPn) || JidUtils.IsHostedPnUser(callerPn)) ? JidUtils.JidDecode(callerPn)?.User : null;
                if (callerPnUser == null) return;

                // mappings are stored per account, so a hosted device maps through its account LID
                var lid = $"{creatorLidUser}@lid";
                var pn = $"{callerPnUser}{S_WHATSAPP_NET}";
                try
                {
                    await Repository.LidMigrationLocks.RunAsync($"lid-migration:{pn}", async () =>
                    {
                        var existingPn = await Repository.LidMapping.GetPnForLidAsync(lid).ConfigureAwait(false);
                        if (existingPn == null || JidUtils.JidDecode(existingPn)?.User != callerPnUser)
                        {
                            await Repository.LidMapping.StoreLidPnMappingsAsync([new LidMapping(pn, lid)]).ConfigureAwait(false);
                        }

                        // the device-qualified caller PN, so that device's session is included
                        await Repository.MigrateSessionAsync(callerPn!, lid).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug(new { ex.Message }, "failed to store call caller LID mapping");
                }
            }
            else if (string.IsNullOrEmpty(call.CallerPn))
            {
                try
                {
                    var pn = await Repository.LidMapping.GetPnForLidAsync($"{creatorLidUser}@lid").ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(pn))
                    {
                        call.CallerPn = JidUtils.JidNormalizedUser(pn);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug(new { ex.Message }, "failed to resolve call caller PN from LID");
                }
            }
        }

        /// <summary>Baileys <c>rejectCall</c>: rejects an incoming call. <paramref name="callFrom"/> is the caller (<see cref="WaCallEvent.From"/>).</summary>
        public async Task RejectCall(string callId, string callFrom)
        {
            await QueryAsync(CallUtils.BuildRejectCallStanza(Creds!.Me.ID, callId, callFrom)).ConfigureAwait(false);
        }

        private static bool SameUser(string? a, string? b)
            => a != null && b != null && JidUtils.JidDecode(a)?.User is { } user && user == JidUtils.JidDecode(b)?.User;

        /// <summary>
        /// Baileys <c>handleMessage</c> (messages-recv.ts): when the stanza named the other address of the sender (<c>RemoteJidAlt</c> /
        /// <c>ParticipantAlt</c>) store the PN to LID pair if it was not known and move the PN sessions to the LID address.
        /// </summary>
        internal async Task StoreAltMappingFromKeyAsync(MessageKey key)
        {
            var alt = !string.IsNullOrEmpty(key.ParticipantAlt) ? key.ParticipantAlt : key.RemoteJidAlt;
            if (string.IsNullOrEmpty(alt))
            {
                return;
            }

            var primaryJid = !string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid;
            if (string.IsNullOrEmpty(primaryJid))
            {
                return;
            }

            try
            {
                // H8: look up, store and migrate as one step per alt jid. Concurrent stanzas of one participant would otherwise each
                // see a missing mapping and each migrate. The step is skipped only when the stored mapping already equals the
                // incoming pair, so a stale mapping (the PN moved to another LID) is reconciled instead of frozen.
                await Repository.LidMigrationLocks.RunAsync($"lid-migration:{alt}", async () =>
                {
                    if (JidUtils.JidDecode(alt)?.Server == "lid")
                    {
                        // compared by user: the stored PN comes back with its device ("27..:0@s.whatsapp.net"), which would never equal the bare jid
                        var existingPn = await Repository.LidMapping.GetPnForLidAsync(alt).ConfigureAwait(false);
                        if (!SameUser(existingPn, primaryJid))
                        {
                            await Repository.LidMapping.StoreLidPnMappingsAsync([new LidMapping(primaryJid, alt)]).ConfigureAwait(false);
                            await Repository.MigrateSessionAsync(primaryJid, alt).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // local lookup only: an unknown PN is simply stored below, no network round trip per message
                        var existingLid = await Repository.LidMapping.GetLidForPnAsync(alt, useUSync: false).ConfigureAwait(false);
                        if (!SameUser(existingLid, primaryJid))
                        {
                            await Repository.LidMapping.StoreLidPnMappingsAsync([new LidMapping(alt, primaryJid)]).ConfigureAwait(false);
                            await Repository.MigrateSessionAsync(alt, primaryJid).ConfigureAwait(false);
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { ex.Message, alt, primaryJid }, "failed to store LID mapping from message key");
            }
        }

        /// <summary>
        /// Baileys <c>handleStatus</c>: a <c>&lt;status&gt;</c> stanza is only valid from status@broadcast, a group or a newsletter (anything else is
        /// nacked with <see cref="NackReasons.ParsingError"/>, <c>&lt;ack class="status" error="487"/&gt;</c>); otherwise it is handled like a message
        /// (decoded with a status kind, answered with a <c>class="status"</c> receipt).
        /// </summary>
        private async Task HandleStatus(BinaryNode node)
        {
            var from = node.getattr("from");
            if (string.IsNullOrEmpty(from) || (!JidUtils.IsJidStatusBroadcast(from) && !JidUtils.IsJidGroup(from) && !JidUtils.IsJidNewsletter(from)))
            {
                await SendMessageAckAsync(node, NackReasons.ParsingError).ConfigureAwait(false);
                return;
            }

            await HandleMessage(node).ConfigureAwait(false);
        }

        private int StatusSessionMode => SocketConfig.GetStatusSessionMode?.Invoke() ?? 1;

        /// <summary>
        /// Baileys <c>handleBotMessage</c>: Meta AI replies (<c>&lt;enc type="msmsg"&gt;</c>) are not Signal-encrypted, they are sealed with a key
        /// derived from the <c>messageSecret</c> of the message we sent the bot (WAWebBotMessageSecret). Without that parent we NACK 495 like WA Web
        /// does when it has no secret; there is no retry receipt for msmsg.
        /// </summary>
        private async Task HandleBotMessage(BinaryNode node, BinaryNode encNode)
        {
            var me = Creds!.Me;
            var metaNode = GetBinaryNodeChild(node, "meta");
            var botNode = GetBinaryNodeChild(node, "bot");
            var acked = false;

            async Task Nack(string reason, object? extra = null)
            {
                Logger.Debug(new { msgId = node.getattr("id"), from = node.getattr("from"), reason, extra }, "could not decrypt msmsg");
                acked = true;
                await SendMessageAckAsync(node, NackReasons.MissingMessageSecret).ConfigureAwait(false);
            }

            try
            {
                if (encNode.content is not byte[] ciphertext || string.IsNullOrEmpty(metaNode?.getattr("target_id")))
                {
                    await Nack("invalid-envelope").ConfigureAwait(false);
                    return;
                }

                MessageDecryptor decoded;
                try
                {
                    decoded = MessageDecoder.DecryptMessageNode(node, me.ID, me.LID, Repository, Logger, StatusSessionMode);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await Nack("undecodable-stanza", new { ex.Message }).ConfigureAwait(false);
                    return;
                }

                var msg = decoded.Msg;
                await processingMutex.RunAsync(msg.Key.RemoteJid ?? "__no-chat__", async () =>
                {
                    var result = await MessageAddon.DecryptAsync(
                        new DecryptMessageAddonInput
                        {
                            Key = msg.Key,
                            Bot = new BotMessageInput
                            {
                                Ciphertext = ciphertext,
                                Author = decoded.Author,
                                TargetId = metaNode!.getattr("target_id"),
                                TargetSenderJid = metaNode.getattr("target_sender_jid"),
                                TargetChatJid = metaNode.getattr("target_chat_jid"),
                                EditTargetId = botNode?.getattr("edit_target_id"),
                                EditType = botNode?.getattr("edit"),
                            }
                        },
                        new MessageAddonDeps
                        {
                            MeId = me.ID,
                            MeLid = me.LID,
                            GetParent = MessageAddon.MakeParentLookup(key => SocketConfig.GetMessage(key, CancellationToken.None)),
                            GetStoredParent = MessageSecretStore.GetAsync,
                            GetPnForLid = jid => Repository.LidMapping.GetPnForLidAsync(jid),
                            GetLidForPn = jid => Repository.LidMapping.GetLidForPnAsync(jid, useUSync: false),
                            Logger = Logger
                        }).ConfigureAwait(false);

                    if (!result.Ok)
                    {
                        await Nack(result.Reason.ToString(), new { targetKey = result.TargetKey, err = result.Error?.Message }).ConfigureAwait(false);
                        return;
                    }

                    if (result.Kind != MessageAddonKind.BotMessage)
                    {
                        await Nack("not-bot-message").ConfigureAwait(false);
                        return;
                    }

                    msg.Message = result.Message;
                    acked = true;
                    await SendReceipt(msg.Key.RemoteJid!, msg.Key.Participant, [msg.Key.Id!], SendActiveReceipts ? MessageReceiptType.Undefined : MessageReceiptType.Inactive).ConfigureAwait(false);
                    CleanMessage(msg, me.ID);
                    await UpsertMessage(msg, node.getattr("offline") != null ? MessageEventType.Append : MessageEventType.Notify).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Error(new { ex.Message, msgId = node.getattr("id") }, "error in handling msmsg");
                if (!acked)
                {
                    await Nack("unhandled-error").ConfigureAwait(false);
                }
            }
        }

        private async Task HandleMessage(BinaryNode node)
        {
            var encNode = GetBinaryNodeChild(node, "enc");
            if (encNode?.getattr("type") == "msmsg")
            {
                await HandleBotMessage(node, encNode).ConfigureAwait(false);
                return;
            }

            // set once the stanza was answered (receipt or ack), so the error path does not answer it twice
            var acked = false;
            try
            {
                var statusSessionMode = StatusSessionMode;
                var msg = MessageDecoder.DecryptMessageNode(node, Creds.Me.ID, Creds.Me.LID, Repository, Logger, statusSessionMode);

                await StoreAltMappingFromKeyAsync(msg.Msg.Key).ConfigureAwait(false);

                if (msg.Msg.Message?.ProtocolMessage?.Type == Message.Types.ProtocolMessage.Types.Type.SharePhoneNumber)
                {
                    if (node.getattr("sender_pn") != null)
                    {
                        //Share Phone Number Handle Here
                    }
                }

                await processingMutex.RunAsync(node.getattr("from") ?? "", async () =>
                {
                    await msg.DecryptAsync();
                    var msgKey = msg.Msg.Key!;

                    if (SocketConfig.EnableRecentMessageCache && msgKey.RemoteJid != null && msgKey.Id != null && msg.Msg.Message != null)
                    {
                        RetryManager.AddRecentMessage(msgKey.RemoteJid, msgKey.Id, msg.Msg.Message);
                    }

                    // message failed to decrypt
                    if (msg.Msg.MessageStubType == WebMessageInfo.Types.StubType.Ciphertext && msg.Category != "peer")
                    {
                        var now = SocketConfig.TimeProvider.GetUtcNow().ToUnixTimeSeconds();
                        var messageAge = now - (long)msg.Msg.MessageTimestamp;

                        if (msg.Msg.MessageStubParameters.FirstOrDefault() == NoMessageFoundErrorText)
                        {
                            // Message arrived without encryption (e.g. CTWA ads messages).
                            // Check if this is eligible for placeholder resend (matching WA Web filters).
                            var unavailableType = GetBinaryNodeChild(node, "unavailable")?.getattr("type");
                            if (unavailableType is "bot_unavailable_fanout" or "hosted_unavailable_fanout" or "view_once_unavailable_fanout")
                            {
                                Logger.Debug(new { msgId = msgKey.Id, unavailableType }, "skipping placeholder resend for excluded unavailable type");
                                acked = true;
                                await SendMessageAckAsync(node).ConfigureAwait(false);
                                return;
                            }

                            if (messageAge > PlaceholderMaxAgeSeconds)
                            {
                                Logger.Debug(new { msgId = msgKey.Id, messageAge }, "skipping placeholder resend for old message");
                                acked = true;
                                await SendMessageAckAsync(node).ConfigureAwait(false);
                                return;
                            }

                            // Request the real content from the phone via placeholder resend PDO. The CIPHERTEXT stub is upserted as the
                            // placeholder (like WA Web's processPlaceholderMsg) and the request id goes to messageStubParameters[1], so
                            // consumers can correlate it with the PDO response (messages.upsert requestId).
                            StartPlaceholderResend(msg.Msg);
                            acked = true;
                            await SendMessageAckAsync(node).ConfigureAwait(false);
                            // no return: falls through to the upsert so the stub is emitted
                        }
                        else
                        {
                            // skip retry for expired status messages (>24h old), group status addons included
                            if ((msg.StatusKind is StatusKinds.Personal or StatusKinds.Group || msg.IsGroupStatus) && messageAge > StatusExpirySeconds)
                            {
                                Logger.Debug(new { msgId = msgKey.Id, messageAge, remoteJid = msgKey.RemoteJid }, "skipping retry for expired status message");
                                acked = true;
                                await SendMessageAckAsync(node).ConfigureAwait(false);
                                return;
                            }

                            Logger.Debug("[handleMessage] Attempting retry request for failed decryption");

                            // WAWeb only retry-receipts here; the server emits PreKeyLow if prekeys run low
                            await retryMutex.RunAsync(async () =>
                            {
                                try
                                {
                                    if (!IsConnected)
                                    {
                                        Logger.Debug(new { node }, "Connection closed, skipping retry");
                                        return;
                                    }

                                    await SendRetryRequest(node, encNode == null, statusSessionMode, msg.StatusKind).ConfigureAwait(false);
                                    if (SocketConfig.RetryRequestDelayMs > 0)
                                    {
                                        await Task.Delay(TimeSpan.FromMilliseconds(SocketConfig.RetryRequestDelayMs), SocketConfig.TimeProvider).ConfigureAwait(false);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(new { ex.Message }, "Failed to send retry");
                                }

                                acked = true;
                                await SendMessageAckAsync(node, NackReasons.UnhandledError).ConfigureAwait(false);
                            }).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        if (msgKey.Id != null) RetryManager.CancelPendingPhoneRequest(msgKey.Id);

                        if (!JidUtils.IsJidNewsletter(msgKey.RemoteJid))
                        {
                            // no type in the receipt => message delivered
                            var type = MessageReceiptType.Undefined;
                            var participant = msgKey.Participant;
                            if (msg.Category == "peer") // special peer message
                            {
                                type = MessageReceiptType.PeerMsg;
                            }
                            else if (msgKey.FromMe) // message was sent by us from a different device
                            {
                                type = MessageReceiptType.Sender;
                                // need to specially handle this case (Baileys: LID chats are answered to the author device)
                                participant = SenderReceiptParticipant(msgKey, participant, msg.Author);
                            }
                            else if (!SendActiveReceipts)
                            {
                                type = MessageReceiptType.Inactive;
                            }

                            // the receipt answers the stanza (as in Baileys no separate ack is sent)
                            acked = true;
                            // WAWebDeliveryReceiptClassUtils: personal and channel statuses, and group statuses flagged on the stanza, get
                            // class="status"; a wrapped post in a plain <message> gets no class
                            var receiptClass = msg.StatusKind is StatusKinds.Personal or StatusKinds.Channel || MessageDecoder.IsGroupStatusStanza(node) ? "status" : null;
                            await SendReceipt(msgKey.RemoteJid, participant, [msgKey.Id!], type, receiptClass).ConfigureAwait(false);

                            var isAnyHistoryMsg = HistoryUtil.GetHistoryMsg(msg.Msg.Message);
                            if (isAnyHistoryMsg != null)
                            {
                                var jid = JidUtils.JidNormalizedUser(msgKey.RemoteJid);
                                await SendReceiptAsync(jid, default, MessageReceiptType.HistSync, msgKey.Id!).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            acked = true;
                            await SendMessageAckAsync(node).ConfigureAwait(false);
                            Logger.Debug(new { key = msg.Msg.Key }, "processed newsletter message without receipts");
                        }
                    }

                    CleanMessage(msg.Msg, Creds.Me.ID);

                    await UpsertMessage(msg.Msg, node.getattr("offline") != null ? MessageEventType.Append : MessageEventType.Notify);
                    MaybeAutoImportGroupHistory(msg.Msg);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error(new { ex.Message, stack = ex.StackTrace, node }, "error in handling message");
                if (!acked)
                {
                    await SendMessageAckAsync(node, NackReasons.UnhandledError).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Baileys <c>NO_MESSAGE_FOUND_ERROR_TEXT</c> (also what <see cref="MessageDecryptor"/> stores for a stanza without payload).</summary>
        internal const string NoMessageFoundErrorText = "Message absent from node";
        private const long PlaceholderMaxAgeSeconds = 14 * 24 * 60 * 60;
        private const long StatusExpirySeconds = 24 * 60 * 60;

        /// <summary>
        /// Acks <paramref name="node"/> (Baileys <c>sendMessageAck</c>), optionally as a NACK with <paramref name="errorCode"/> (see
        /// <see cref="NackReasons"/>). Goes through the single writer and is awaited; a failure (closed connection) is logged, not thrown.
        /// </summary>
        private async Task SendMessageAckAsync(BinaryNode node, int? errorCode = null)
        {
            var stanza = StanzaAck.Build(node, errorCode, Creds?.Me?.ID);
            Logger.Debug(new { recv = new { node.tag, node.attrs }, sent = stanza.attrs }, "sent ack");
            try
            {
                await SendNodeAsync(stanza).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error(new { ex.Message, node.tag, id = node.getattr("id") }, "failed to ack stanza");
            }
        }

        /// <summary>Baileys handleMessage: for a message sent by our other device the receipt goes to the author when the chat is a LID one (by <c>remoteJid</c> or <c>remoteJidAlt</c>), else to the raw key participant.</summary>
        internal static string? SenderReceiptParticipant(MessageKey key, string? participant, string? author)
            => JidUtils.IsLidUser(key.RemoteJid ?? "") || JidUtils.IsLidUser(key.RemoteJidAlt ?? "") ? author : participant;

        private Task SendReceiptAsync(string jid, string? participant, string type, params string[] messageIds)
            => SendReceipt(jid, participant, messageIds, type);

        /// <summary>
        /// A PN session jid canonicalised to its LID with a local-only lookup (Baileys <c>getLIDForPN(pn, { useUSync: false })</c>), so the
        /// recreate throttle treats both addresses of one device as one. Other jids and PNs without a known LID are returned unchanged.
        /// </summary>
        internal async Task<string> CanonicalSessionJidAsync(string jid)
        {
            if (!JidUtils.IsPnUser(jid) && !JidUtils.IsHostedPnUser(jid)) return jid;
            return await Repository.LidMapping.GetLidForPnAsync(jid, useUSync: false).ConfigureAwait(false) ?? jid;
        }

        /// <summary>
        /// Baileys <c>sendRetryRequest</c>: asks the sender to re-send a message we could not decrypt. Bounded by the retry counter of
        /// <see cref="RetryManager"/>; from the second request on (or when forced) the receipt carries a fresh pre-key bundle.
        /// </summary>
        private async Task SendRetryRequest(BinaryNode node, bool forceIncludeKeys = false, int? statusSessionMode = null, string? decodedStatusKind = null)
        {
            var mode = statusSessionMode ?? StatusSessionMode;
            // the session is with the author of the message (the participant of a group or status), not with node.from (the group)
            var decoded = MessageDecoder.DecryptMessageNode(node, Creds.Me.ID, Creds.Me.LID, Repository, Logger, mode);
            var sessionJid = decoded.Author;
            var statusKind = decodedStatusKind ?? decoded.StatusKind;
            var msgKey = decoded.Msg.Key!;
            var msgId = node.attrs["id"];

            // atomic check and increment (Baileys tryIncrement): parallel requests for a message cannot both pass the limit check
            var (proceed, attemptCount) = RetryManager.TryIncrement(msgId);
            if (!proceed)
            {
                Logger.Debug(new { msgId, count = attemptCount }, "reached retry limit, clearing");
                RetryManager.MarkRetryFailed(msgId);
                return;
            }

            // a stable participant: participant-less stanzas must not collapse into one bucket
            var retryCacheKey = MessageRetryManager.RetryCacheKey(msgId, msgKey.Participant, msgKey.RemoteJid, node.getattr("from"));
            RetryManager.SetRetryRequestCount(retryCacheKey, attemptCount);
            var retryCount = RetryManager.GetRetryRequestCount(retryCacheKey) is > 0 and var recorded ? recorded : 1;

            var fromJid = node.attrs["from"];
            var sessionScope = MessageDecoder.GetStatusSessionScope(node, mode);

            // Check if we should recreate the session
            var shouldRecreateSession = false;
            if (SocketConfig.EnableAutoSessionRecreation && SocketConfig.EnableRecentMessageCache && retryCount > 1)
            {
                try
                {
                    var hasSession = await Repository.ValidateSessionAsync(sessionJid, sessionScope).ConfigureAwait(false);
                    // the throttle is keyed by signal address, so a PN and its LID share one entry; the status ratchet has its own
                    var canonicalSessionJid = await CanonicalSessionJidAsync(sessionJid).ConfigureAwait(false);
                    var retrySessionKey = new ProtocolAddress(canonicalSessionJid).ToString() + (sessionScope == SessionScope.Status ? SignalStorage.StatusSessionSuffix : "");
                    var result = RetryManager.ShouldRecreateSession(retrySessionKey, hasSession);
                    shouldRecreateSession = result.Recreate;
                    if (shouldRecreateSession)
                    {
                        Logger.Debug(new { fromJid, retryCount, reason = result.Reason }, "recreating session for retry");
                        // delete only the session of this author (and ratchet) to force recreation
                        await Repository.DeleteSessionAsync(sessionJid, sessionScope).ConfigureAwait(false);
                        forceIncludeKeys = true;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(new { ex.Message, fromJid }, "failed to check session recreation");
                }
            }

            if (retryCount <= 2)
            {
                // ask our phone for the message as well, after a delay (whatsmeow does the same)
                var phoneRequestKey = msgKey;

                RetryManager.SchedulePhoneRequest(msgId, async () =>
                {
                    try
                    {
                        var requestId = await RequestPlaceholderResend(phoneRequestKey).ConfigureAwait(false);
                        Logger.Debug($"sendRetryRequest: requested placeholder resend ({requestId}) for message {msgId} (scheduled)");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Warn(new { ex.Message, msgId }, "failed to send scheduled phone request");
                    }
                });
            }

            var deviceIdentity = ValidateConnectionUtil.EncodeSignedDeviceIdentity(Creds.Account, true);

            // generating the pre-key and sending the receipt happen in one key-store transaction (Baileys sendRetryRequest)
            await Keys.TransactionAsync(async () =>
            {
                var receipt = RetryReceipt.Build(node, retryCount, Creds.RegistrationId, statusKind != null ? "status" : null);

                if (retryCount > 1 || forceIncludeKeys || shouldRecreateSession)
                {
                    var preKey = (await ValidateConnectionUtil.GetNextPreKeys(Creds, Keys, 1).ConfigureAwait(false)).First();
                    RetryReceipt.AddKeys(receipt, Creds.SignedIdentityKey.Public, preKey, Creds.SignedPreKey, deviceIdentity);

                    EV.Emit(EmitType.Update, Creds);
                }

                await SendNodeAsync(receipt).ConfigureAwait(false);
                Logger.Info(new { msgAttrs = node.attrs, retryCount }, "sent retry receipt");
            }, Creds.Me.ID).ConfigureAwait(false);
        }

        #endregion

        /// <summary>
        /// Baileys <c>downloadMediaMessage</c> with a reupload context: when the download fails with 404 or 410 (the media expired on the CDN) the
        /// phone is asked to re-upload it (<see cref="UpdateMediaMessage"/>) and the download is tried once more.
        /// </summary>
        public async Task<MediaDownload> DownloadMediaMessage(WebMessageInfo message, CancellationToken ct = default)
        {
            try
            {
                return await DownloadMediaMessage(message.Message).ConfigureAwait(false);
            }
            catch (Exception ex) when (MediaMessageUtil.IsReuploadRequired(ex))
            {
                Logger.Info(new { key = message.Key }, "sending reupload media request...");
                message = await UpdateMediaMessage(message, ct).ConfigureAwait(false);
                return await DownloadMediaMessage(message.Message).ConfigureAwait(false);
            }
        }

        public async Task<MediaDownload> DownloadMediaMessage(Message message)
        {
            if (message.ImageMessage != null)
            {
                var attachement = message.ImageMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "image", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                    FileName = attachement.Caption + ".jpg",
                    Caption = attachement.Caption,
                };
            }
            if (message.DocumentMessage != null)
            {
                var attachement = message.DocumentMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "document", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                    FileName = attachement.FileName,
                    Caption = attachement.Caption,
                };
            }
            if (message.AudioMessage != null)
            {
                var attachement = message.AudioMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "audio", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                };
            }
            if (message.VideoMessage != null)
            {
                var attachement = message.VideoMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "video", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                    Caption = attachement.Caption,
                };
            }
            if (message.StickerMessage != null)
            {
                var attachement = message.StickerMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "sticker", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                };
            }
            if (message.PtvMessage != null)
            {
                var attachement = message.PtvMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "ptv", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                };
            }
            if (message.PtvMessage != null)
            {
                var attachement = message.PtvMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.DirectPath,
                    FileEncSha256 = attachement.FileEncSha256,
                    FileSha256 = attachement.FileSha256,
                    FileSizeBytes = attachement.FileLength,
                    MediaKey = attachement.MediaKey
                }, "ptv", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Mimetype,
                };
            }
            if (message.ProductMessage != null)
            {
                var attachement = message.ProductMessage;
                var result = await MediaMessageUtil.DownloadContentFromMessage(new ExternalBlobReference()
                {
                    DirectPath = attachement.Catalog.CatalogImage.DirectPath,
                    FileEncSha256 = attachement.Catalog.CatalogImage.FileEncSha256,
                    FileSha256 = attachement.Catalog.CatalogImage.FileSha256,
                    FileSizeBytes = attachement.Catalog.CatalogImage.FileLength,
                    MediaKey = attachement.Catalog.CatalogImage.MediaKey
                }, "image", new MediaDownloadOptions());
                return new MediaDownload()
                {
                    Data = result,
                    MimeType = attachement.Catalog.CatalogImage.Mimetype,
                };
            }

            throw new NotSupportedException($"Message does not have a media attached");
        }
    }
}
