using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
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
                mappings => Repository.LidMapping.StoreLidPnMappingsAsync(mappings));
            events["CB:message"] = node => ProcessNode(OfflineNodeTypes.Message, node, "processing message", HandleMessage);
            events["CB:call"] = node => ProcessNode(OfflineNodeTypes.Call, node, "handling call", HandleCall);
            events["CB:receipt"] = node => ProcessNode(OfflineNodeTypes.Receipt, node, "handling receipt", HandleReceipt);
            events["CB:notification"] = node => ProcessNode(OfflineNodeTypes.Notification, node, "handling notification", HandleNotification);
            events["CB:ack,class:message"] = OnHandleAck;

            offlineNodeProcessor = new OfflineNodeProcessor(
                new Dictionary<string, Func<BinaryNode, Task>>
                {
                    [OfflineNodeTypes.Message] = HandleMessage,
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
            return await ProcessNodeWithBuffer(node, "handling ack", HandleBadAck);
        }

        /// <summary>
        /// Baileys <c>handleBadAck</c>: an ack carrying an <c>error</c> means the server (or a device) rejected the message, which is
        /// reported as a <c>messages.update</c> with status ERROR. The phash resend is disabled like upstream (it loops).
        /// </summary>
        private async Task HandleBadAck(BinaryNode node)
        {
            var key = new MessageKey()
            {
                RemoteJid = node.getattr("from") ?? "",
                FromMe = true,
                Id = node.getattr("id") ?? ""
            };

            var error = node.getattr("error");
            if (error == null)
            {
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
                    var update = GetBinaryNodeChild(node, "collection");
                    if (update != null)
                    {
                        var name = update.attrs["name"];
                        await ResyncAppState([name], false);
                    }
                    break;
                case "picture":
                    var setPicture = GetBinaryNodeChild(node, "set");
                    var delPicture = GetBinaryNodeChild(node, "delete");

                    var contact = StateReader.GetContact(from);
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
                    Logger.Warn(new { nodeType }, "Node type in Process Notification has not been implemented");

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
        }


        private async Task HandleReceipt(BinaryNode node)
        {
            var isLid = node.getattr("from")?.Contains("lid") ?? false;
            var participant = node.getattr("participant");
            var from = node.getattr("from");
            var recipient = node.getattr("recipient");
            var isNodeFromMe = JidUtils.AreJidsSameUser(participant ?? from, isLid ? Creds.Me.LID : Creds.Me.ID);
            var remoteJid = (!isNodeFromMe || JidUtils.IsJidGroup(from) || JidUtils.IsJidNewsletter(from)) ? from : recipient;

            var key = new MessageKey()
            {
                RemoteJid = remoteJid,
                // Baileys: fromMe = !recipient || ((type is retry|sender) && isNodeFromMe)
                FromMe = string.IsNullOrEmpty(recipient) || ((node.getattr("type") == "retry" || node.getattr("type") == "sender") && isNodeFromMe),
                Id = node.attrs["id"]
            };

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
            await processingMutex.RunAsync(remoteJid, async () =>
            {
                var status = GetStatusFromReceiptType(node.getattr("type"));

                // basically, we only want to know when a message from us has been delivered to/read by the other person
                // or another device of ours has read some messages
                if (status > WebMessageInfo.Types.Status.DeliveryAck || !isNodeFromMe)
                {
                    if (JidUtils.IsJidGroup(remoteJid))
                    {
                        //Message Receipt Update
                        List<MessageReceipt> messages = new List<MessageReceipt>();
                        var t = Convert.ToInt64(node.attrs["t"]);
                        foreach (var item in ids)
                        {
                            var receipt = new MessageReceipt()
                            {
                                MessageID = item,
                                RemoteJid = remoteJid,
                                Status = status,
                                Time = t
                            };
                            messages.Add(receipt);
                        }
                        EV.Emit(EmitType.Update, messages.ToArray());
                    }
                    else
                    {
                        List<WebMessageInfo> messages = new List<WebMessageInfo>();
                        foreach (var id in ids)
                        {
                            var message = StateReader.GetMessage(id);
                            if (message != null)
                            {
                                var model = message.ToMessageInfo();
                                if (model.Status != status)
                                {
                                    model.Status = status;
                                    messages.Add(model);
                                }
                            }
                        }
                        if (messages.Count > 0)
                            EV.Emit(EmitType.Update, new MessageEventModel(MessageEventType.Update, messages.ToArray()));
                        //Message Update
                    }
                }

                if (node.getattr("type") == "retry")
                {
                    // correctly set who is asking for the retry
                    key.Participant = !string.IsNullOrEmpty(key.Participant) ? key.Participant : from;
                    var retryNode = GetBinaryNodeChild(node, "retry");
                    if (!string.IsNullOrEmpty(ids[0]) && !string.IsNullOrEmpty(key.Participant) && RetryManager.WillSendMessageAgain(ids[0], key.Participant))
                    {
                        if (key.FromMe)
                        {
                            RetryManager.UpdateSendMessageAgainCount(ids[0], key.Participant);
                            Logger.Debug(new { node.attrs, key }, "recv retry request");
                            // re-sending involves network round trips: run it after the per-JID lock is released
                            resend = () => SendMessagesAgain(key, ids, retryNode, node);
                        }
                        else
                        {
                            Logger.Info(new { node.attrs, key }, "recv retry for not fromMe message");
                        }
                    }
                    else
                    {
                        Logger.Info(new { node.attrs, key }, "will not send message again, as sent too many times");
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
        private async Task SendMessagesAgain(MessageKey key, List<string> ids, BinaryNode? retryNode, BinaryNode receiptNode)
        {
            var remoteJid = key.RemoteJid;
            var participant = !string.IsNullOrWhiteSpace(key.Participant) ? key.Participant : remoteJid;

            var retryCount = int.TryParse(retryNode?.getattr("count"), out var parsedCount) && parsedCount > 0 ? parsedCount : 1;
            var msgId = ids[0];

            var msgs = new List<Message?>();
            foreach (var id in ids)
            {
                Message? msg = null;
                if (SocketConfig.EnableRecentMessageCache)
                {
                    var cached = RetryManager.GetRecentMessage(remoteJid, id);
                    if (cached != null)
                    {
                        msg = cached.Message;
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
                msgs.Add(msg);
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
                            await Repository.DeleteSessionAsync(participant).ConfigureAwait(false);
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
                    var decision = RetryManager.ShouldRecreateSession(participant, hasSession, MessageRetryManager.ParseRetryErrorCode(retryNode?.getattr("error")));
                    shouldRecreateSession = decision.Recreate;
                    recreateReason = decision.Reason;
                    if (shouldRecreateSession)
                    {
                        Logger.Debug(new { participant, retryCount, reason = recreateReason }, "recreating session for outgoing retry");
                        await Repository.DeleteSessionAsync(participant).ConfigureAwait(false);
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
                if (msg != null && RetryManager.WillSendMessageAgain(ids[i], participant))
                {
                    RetryManager.UpdateSendMessageAgainCount(ids[i], participant);
                    var msgRelayOpts = new MessageRelayOptions()
                    {
                        MessageID = ids[i]
                    };

                    if (sendToAll)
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
                var call = CallUtils.ParseCallNode(node, CallOffers, SocketConfig.TimeProvider.GetUtcNow());
                EV.Emit(BaileysEvents.Call, new[] { call });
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

        /// <summary>Baileys <c>rejectCall</c>: rejects an incoming call. <paramref name="callFrom"/> is the caller (<see cref="WaCallEvent.From"/>).</summary>
        public async Task RejectCall(string callId, string callFrom)
        {
            await QueryAsync(CallUtils.BuildRejectCallStanza(Creds!.Me.ID, callId, callFrom)).ConfigureAwait(false);
        }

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
                if (JidUtils.JidDecode(alt)?.Server == "lid")
                {
                    if (await Repository.LidMapping.GetPnForLidAsync(alt).ConfigureAwait(false) == null)
                    {
                        await Repository.LidMapping.StoreLidPnMappingsAsync([new LidMapping(primaryJid, alt)]).ConfigureAwait(false);
                        await Repository.MigrateSessionAsync(primaryJid, alt).ConfigureAwait(false);
                    }
                }
                else
                {
                    await Repository.LidMapping.StoreLidPnMappingsAsync([new LidMapping(alt, primaryJid)]).ConfigureAwait(false);
                    await Repository.MigrateSessionAsync(alt, primaryJid).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn(new { ex.Message, alt, primaryJid }, "failed to store LID mapping from message key");
            }
        }

        private async Task HandleMessage(BinaryNode node)
        {
            var encNode = GetBinaryNodeChild(node, "enc");
            // Baileys: temporary fix for crashes and issues resulting of failed msmsg decryption
            if (encNode?.getattr("type") == "msmsg")
            {
                Logger.Debug(new { key = node.getattr("key") }, "ignored msmsg");
                await SendMessageAckAsync(node, NackReasons.MissingMessageSecret).ConfigureAwait(false);
                return;
            }

            // set once the stanza was answered (receipt or ack), so the error path does not answer it twice
            var acked = false;
            try
            {
                var msg = MessageDecoder.DecryptMessageNode(node, Creds.Me.ID, Creds.Me.LID, Repository, Logger);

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
                            // skip retry for expired status messages (>24h old)
                            if (JidUtils.IsJidStatusBroadcast(msgKey.RemoteJid) && messageAge > StatusExpirySeconds)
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

                                    await SendRetryRequest(node, encNode == null).ConfigureAwait(false);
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
                            await SendReceiptAsync(msgKey.RemoteJid, participant, type, msgKey.Id!).ConfigureAwait(false);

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
        /// Baileys <c>sendRetryRequest</c>: asks the sender to re-send a message we could not decrypt. Bounded by the retry counter of
        /// <see cref="RetryManager"/>; from the second request on (or when forced) the receipt carries a fresh pre-key bundle.
        /// </summary>
        private async Task SendRetryRequest(BinaryNode node, bool forceIncludeKeys = false)
        {
            var msgId = node.attrs["id"];

            if (RetryManager.HasExceededMaxRetries(msgId))
            {
                Logger.Debug(new { msgId }, "reached retry limit, clearing");
                RetryManager.MarkRetryFailed(msgId);
                return;
            }

            var retryCount = RetryManager.IncrementRetryCount(msgId);
            var fromJid = node.attrs["from"];

            // Check if we should recreate the session
            var shouldRecreateSession = false;
            if (SocketConfig.EnableAutoSessionRecreation && SocketConfig.EnableRecentMessageCache && retryCount > 1)
            {
                try
                {
                    var hasSession = await Repository.ValidateSessionAsync(fromJid).ConfigureAwait(false);
                    var result = RetryManager.ShouldRecreateSession(fromJid, hasSession);
                    shouldRecreateSession = result.Recreate;
                    if (shouldRecreateSession)
                    {
                        Logger.Debug(new { fromJid, retryCount, reason = result.Reason }, "recreating session for retry");
                        // delete the existing session to force recreation
                        await Repository.DeleteSessionAsync(fromJid).ConfigureAwait(false);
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
                var phoneRequestKey = MessageDecoder.DecryptMessageNode(node, Creds.Me.ID, Creds.Me.LID, Repository, Logger).Msg.Key!;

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
                var receipt = RetryReceipt.Build(node, retryCount, Creds.RegistrationId);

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
