using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAUSync;
using Proto;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using static BaileysCSharp.Core.Defaults.ChatConstants;
using static BaileysCSharp.Core.Utils.ChatUtils;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Socket
{
    public abstract class ChatSocket : BaseSocket
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                connectionTap?.Dispose();
                lidMappingTap?.Dispose();
                TcTokens.Dispose();
                syncState.Dispose();
                processingMutex.Dispose();
                MessageSecretStore.Dispose();
            }
        }

        protected ProcessingMutex processingMutex;

        /// <summary>
        /// Baileys <c>messageSecretStore</c>: the secrets of messages this socket sends, receives and syncs, kept in the auth key store so addons to
        /// them (poll votes, event responses, encrypted reactions and comments, edits, bot replies) decrypt without <see cref="SocketConfig.GetMessage"/>.
        /// </summary>
        public MessageSecretStore MessageSecretStore { get; }

        /// <summary>Baileys' <c>syncState</c>: Connecting, AwaitingInitialSync, Syncing, Online.</summary>
        private readonly SyncStateMachine syncState;

        internal SyncPhase SyncPhase => syncState.Phase;

        /// <summary>The persisted index of tctoken storage ids (Baileys <c>tcTokenKnownJids</c>).</summary>
        protected TcTokenIndex TcTokens { get; }

        /// <summary>Baileys <c>placeholderResendCache</c>: message ids with an outstanding placeholder resend request (see <see cref="PlaceholderResender"/>).</summary>
        internal PlaceholderResendCache PlaceholderResends { get; }

        public ChatSocket([NotNull] SocketConfig config) : base(config)
        {
            processingMutex = new ProcessingMutex();
            MessageSecretStore = new MessageSecretStore(Keys, () => Creds?.Me?.ID, Logger,
                jid => Repository.LidMapping.GetPnForLidAsync(jid), jid => Repository.LidMapping.GetLidForPnAsync(jid, useUSync: false), config.TimeProvider);
            PlaceholderResends = config.PlaceholderResendCache ?? new PlaceholderResendCache(config.TimeProvider);
            TcTokens = new TcTokenIndex(Keys, Logger, SocketConfig.TimeProvider);
            appState = new AppStateSyncer(Keys, node => Query(node), Logger, SocketConfig.AppStateMacVerification, () => IsConnected, () => MediaHost, blockedCollections);
            events["CB:presence"] = HandlePresenceUpdate;
            events["CB:chatstate"] = HandlePresenceUpdate;
            events["CB:ib,,dirty"] = HandleDirtyUpdate;

            syncState = new SyncStateMachine(
                EV,
                () => Creds,
                config.TimeProvider,
                Logger,
                ShouldSyncHistoryMessage,
                () => { blockedCollections.Clear(); return ResyncAppState(ALL_WA_PATCH_NAMES, true); },
                OnUnexpectedError);

            connectionTap = EV.OnSync(BaileysEvents.ConnectionUpdate, Connection_Update);
            // Baileys chats.ts: persist every announced LID/PN pair (sync actions, newsletter linked-profile notifications)
            lidMappingTap = EV.OnSync(BaileysEvents.LidMappingUpdate, mapping => FireAndForget(() => Repository.LidMapping.StoreLidPnMappingsAsync([mapping]), "store lid mapping"));
        }

        private IDisposable? connectionTap;
        private IDisposable? lidMappingTap;

        // runs inline on the emitting thread (like Baileys ev.on), so buffering starts before the next event is emitted
        private void Connection_Update(ConnectionUpdate e)
        {
            try
            {
                if (e.Connection == WAConnectionState.Close)
                {
                    appState.InvalidateConnection();
                    MessageSecretStore.Close();
                    blockedCollections.Clear();
                    privacySettings = null;
                    syncState.HandleConnectionUpdate(e);
                    return;
                }

                if (e.Connection == WAConnectionState.Open)
                {
                    MessageSecretStore.Reopen();
                    if (SocketConfig.FireInitQueries)
                    {
                        FireAndForget(ExecuteInitQueries, "init queries");
                    }

                    try
                    {
                        SendPresenceUpdate(SocketConfig.MarkOnlineOnConnect ? WAPresence.Available : WAPresence.Unavailable);
                    }
                    catch (Exception ex)
                    {
                        OnUnexpectedError(ex, "presence update requests");
                    }
                }

                syncState.HandleConnectionUpdate(e);
            }
            catch (Exception ex)
            {
                OnUnexpectedError(ex, "connection update");
            }
        }

        private void FireAndForget(Func<Task> work, string identifier)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OnUnexpectedError(ex, identifier);
                }
            });
        }

        protected virtual async Task<bool> HandleDirtyUpdate(BinaryNode node)
        {
            var attrs = GetBinaryNodeChild(node, "dirty");
            var type = attrs?.getattr("type");
            switch (type)
            {
                case "account_sync":
                    var lastAccountTypeSync = Creds?.LastAccountSyncTimestamp;
                    if (lastAccountTypeSync != null)
                    {
                        await CleanDirtyBits("account_sync", lastAccountTypeSync);
                    }

                    lastAccountTypeSync = Convert.ToUInt64(attrs.attrs["timestamp"]);
                    if (Creds != null)
                    {
                        Creds.LastAccountSyncTimestamp = lastAccountTypeSync;
                        EV.Emit(EmitType.Update, Creds);
                    }


                    break;
                case "groups":
                    //Will be handled inside groups
                    return false;
                default:
                    Logger.Info(new { node }, $"received unknown sync '{type}'");
                    break;
            }
            return true;
        }

        #region chats

        protected async Task UpsertMessage(WebMessageInfo msg, MessageEventType type)
        {
            EV.Emit(EmitType.Upsert, new MessageEventModel(type, msg));
            //EV.MessageUpsert([msg], type);
            if (!string.IsNullOrWhiteSpace(msg.PushName))
            {
                var jid = msg.Key.FromMe ? Creds.Me.ID : (msg.Key.Participant != "" ? msg.Key.Participant : msg.Key.RemoteJid);
                jid = JidUtils.JidNormalizedUser(jid);

                if (!msg.Key.FromMe)
                {
                    var contact = StateReader.GetContact(jid);
                    if (contact != null)
                    {
                        contact.Notify = msg.PushName;
                        contact.VerifiedName = msg.VerifiedBizName;
                        EV.Emit(EmitType.Update, [contact]);
                    }
                }

                if (msg.Key.FromMe && !string.IsNullOrEmpty(msg.PushName) && Creds.Me.Name != msg.PushName)
                {
                    Creds.Me.Name = msg.PushName;
                    EV.Emit(EmitType.Update, Creds);
                    //EV.CredsUpdate(Creds);
                }

            }

            var historyMsg = HistoryUtil.GetHistoryMsg(msg.Message);
            var shouldProcessHistoryMsg = historyMsg != null ?
                (ShouldSyncHistoryMessage(historyMsg)
                && Constants.PROCESSABLE_HISTORY_TYPES.Contains(historyMsg.SyncType))
                : false;

            // Baileys' state machine: history status events, then Syncing (app state sync follows) or Online + flush
            syncState.OnHistoryNotification(historyMsg, shouldProcessHistoryMsg);

            var t1 = Task.Run(async () =>
            {
                if (shouldProcessHistoryMsg)
                {
                    await syncState.DoAppStateSync();
                }
            });

            var t2 = Task.Run(async () =>
            {
                await ProcessMessageUtil.ProcessMessage(msg, shouldProcessHistoryMsg, Creds, Keys, StateReader, EV, Logger, Repository, PlaceholderResends, key => SocketConfig.GetMessage(key, CancellationToken.None), () => MediaHost, MessageSecretStore, type);
            });
            await Task.WhenAll(t1, t2);
            if (historyMsg?.HasProgress ?? false)
                EV.Emit(EmitType.Update, new SyncState() { Msg = "Sync Data ", Progress = historyMsg.Progress });

            // if the app state key arrives and we are waiting to sync, trigger the sync now
            if (msg?.Message?.ProtocolMessage?.AppStateSyncKeyShare != null)
            {
                await syncState.OnAppStateSyncKeyShare();
                await OnAppStateKeyArrivedAsync();
            }
        }

        /// <summary>Collections parked on a missing app-state key until a key share arrives (Baileys <c>blockedCollections</c>).</summary>
        private readonly BlockedCollections blockedCollections = new();

        internal int BlockedCollectionCount => blockedCollections.Count;

        /// <summary>Baileys <c>appStateConnection</c> / <c>syncAppStateCollection</c>: per-collection sync, patching and connection invalidation.</summary>
        private readonly AppStateSyncer appState;

        /// <summary>
        /// Baileys <c>resyncAppState</c>: pulls the collections page by page, each under its per-collection lock and committed page by page.
        /// A reconnect abandons the unfinished work (see <see cref="AppStateSyncer.InvalidateConnection"/>).
        /// </summary>
        protected async Task ResyncAppState(string[] collections, bool isInitialSync)
        {
            var onMutation = NewAppStateChunkHandler(isInitialSync);
            await EV.CreateBufferedFunction(() => appState.ResyncAsync(collections, onMutation))().ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>creds.update</c> handler for <c>myAppStateKeyId</c>: when an app-state key arrives, resync only the collections that
        /// were blocked on a missing key (WA Web: Blocked -> retry on key arrival).
        /// </summary>
        internal async Task OnAppStateKeyArrivedAsync()
        {
            if (blockedCollections.Count == 0)
            {
                return;
            }

            // in the middle of a full sync, DoAppStateSync handles all collections
            if (syncState.Phase == SyncPhase.Syncing)
            {
                blockedCollections.Clear();
                return;
            }

            var blocked = blockedCollections.Drain();
            Logger.Info(new { collections = blocked }, "app state sync key arrived, re-syncing blocked collections");
            try
            {
                await ResyncAppState(blocked, false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OnUnexpectedError(ex, "blocked collections resync");
            }
        }
        private Action<ChatMutation> NewAppStateChunkHandler(bool isInitialSync)
        {
            return new Action<ChatMutation>((syncAction) =>
            {
                // WhatsApp Web drops the secrets of messages these actions delete
                _ = MessageSecretStore.ApplySyncAction(syncAction);
                ProcessSyncAction(syncAction, EV, Creds, isInitialSync ? Creds.AccountSettings : null, StateReader, Logger, isInitialSync);
            });
        }

        private bool ShouldSyncHistoryMessage(Message.Types.HistorySyncNotification historyMsg)
        {
            return SocketConfig.ShouldSyncHistoryMessage(historyMsg);
        }

        public async Task CleanDirtyBits(string type, ulong? fromTimestamp = null)
        {
            await Task.Yield();
            Logger.Info(new { DateTime.Now }, "clean dirty bits " + type);

            var attrs = new Dictionary<string, string>()
            {
                {"type", type }
            };
            if (fromTimestamp != null)
            {
                attrs["timestamp"] = $"{fromTimestamp}";
            }

            SendNode(new BinaryNode(type)
            {
                tag = "iq",
                attrs =
                {
                    {"to", S_WHATSAPP_NET },
                    {"type" , "set" },
                    {"xmlns", "urn:xmpp:whatsapp:dirty"  },
                    {"id", GenerateMessageTag() },
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "clean",
                        attrs = attrs
                    }
                }
            });
        }

        /// <summary>Baileys <c>privacyQuery</c>: <c>&lt;iq xmlns="privacy" type="set"&gt;&lt;privacy&gt;&lt;category name value/&gt;&lt;/privacy&gt;&lt;/iq&gt;</c>.</summary>
        public async Task PrivacyQuery(string name, string value)
        {
            var category = new BinaryNode("category");
            category.attrs["name"] = name;
            category.attrs["value"] = value.ToLowerInvariant();

            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {"xmlns","privacy" },
                    {"to",S_WHATSAPP_NET },
                    {"type" ,"set" },
                },
                content = new BinaryNode[]
                {
                    new BinaryNode("privacy", category)
                }
            };
            await Query(node);
        }

        public async Task UpdateMessagesPrivacy(WAPrivacyMessagesValue value)
        {
            await PrivacyQuery("messages", value.ToString());
        }

        public async Task UpdateCallPrivacy(WAPrivacyCallValue value)
        {
            await PrivacyQuery("calladd", value.ToString());
        }

        public async Task UpdateLastSeenPrivacy(WAPrivacyValue value)
        {
            await PrivacyQuery("last", value.ToString());
        }

        public async Task UpdateOnlinePrivacy(WAPrivacyOnlineValue value)
        {
            await PrivacyQuery("online", value.ToString());
        }

        public async Task UpdateProfilePicturePrivacy(WAPrivacyValue value)
        {
            await PrivacyQuery("profile", value.ToString());
        }

        public async Task UpdateStatusPrivacy(WAPrivacyValue value)
        {
            await PrivacyQuery("status", value.ToString());
        }

        public async Task UpdateReadReceiptsPrivacy(WAReadReceiptsValue value)
        {
            await PrivacyQuery("readreceipts", value.ToString());
        }

        public async Task UpdateGroupsAddPrivacy(WAPrivacyGroupAddValue value)
        {
            await PrivacyQuery("groupadd", value.ToString());
        }

        public async Task UpdateDefaultDisappearingMode(ulong duration)
        {
            await Query(new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {"xmlns", "disappearing_mode" },
                    {"to",S_WHATSAPP_NET },
                    {"type","set" }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "disappearing_mode",
                        attrs =
                        {
                            {"duration",$"{duration}" }
                        }
                    }
                }
            });
        }

        /// <summary>
        /// Baileys <c>onWhatsApp</c> (usync <c>contact</c> protocol): which of the given phone numbers / jids are on WhatsApp.
        /// LIDs are not supported and skipped with a warning.
        /// </summary>
        public async Task<OnWhatsAppResult[]> OnWhatsApp(params string[] jids)
        {
            var query = new USyncQuery();
            var contactEnabled = false;
            foreach (var jid in jids)
            {
                if (JidUtils.IsLidUser(jid))
                {
                    Logger.Warn("LIDs are not supported with onWhatsApp");
                    continue;
                }

                if (!contactEnabled)
                {
                    contactEnabled = true;
                    query.WithContactProtocol();
                }

                // ensures only one '+' and no server / device part
                var phone = $"+{jid.Replace("+", "").Split('@')[0].Split(':')[0]}";
                query.WithUser(new USyncUser().WithPhone(phone));
            }

            if (query.Users.Count == 0)
            {
                return [];
            }

            var result = await ExecuteUSyncQueryAsync(query).ConfigureAwait(false);
            if (result == null)
            {
                return [];
            }

            return result.List.Where(x => x.Contact != null).Select(x => new OnWhatsAppResult(x.Id, x.Contact!.Value)).ToArray();
        }

        /// <summary>Baileys <c>fetchStatus</c> (usync <c>status</c> protocol) for several users: one item per user, see <see cref="USyncQueryResultItem.Status"/>.</summary>
        public async Task<IReadOnlyList<USyncQueryResultItem>> FetchStatuses(params string[] jids)
        {
            var query = new USyncQuery().WithStatusProtocol();
            foreach (var jid in jids)
            {
                query.WithUser(new USyncUser().WithId(jid));
            }

            var result = await ExecuteUSyncQueryAsync(query).ConfigureAwait(false);
            return result?.List ?? [];
        }

        /// <summary>Status (about) of one user; an empty result when the user is unknown or hides it.</summary>
        public async Task<StatusResult> FetchStatus(string jid)
        {
            var results = await FetchStatuses(jid).ConfigureAwait(false);
            var status = results.FirstOrDefault()?.Status;
            if (status == null)
            {
                return new StatusResult();
            }

            return new StatusResult()
            {
                SetAt = (ulong)Math.Max(0, status.SetAt.ToUnixTimeSeconds()),
                Status = status.Status ?? ""
            };
        }

        /// <summary>Baileys <c>fetchDisappearingDuration</c> (usync <c>disappearing_mode</c> protocol): the default disappearing duration of each user.</summary>
        public async Task<IReadOnlyList<USyncQueryResultItem>> FetchDisappearingDuration(params string[] jids)
        {
            var query = new USyncQuery().WithDisappearingModeProtocol();
            foreach (var jid in jids)
            {
                query.WithUser(new USyncUser().WithId(jid));
            }

            var result = await ExecuteUSyncQueryAsync(query).ConfigureAwait(false);
            return result?.List ?? [];
        }

        //TODO updateProfilePicture

        public async Task RemoveProfilePicture(string jid)
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs = {
                    {
                        "to", JidUtils.JidNormalizedUser(jid)
                    } ,
                    {
                        "type", "set"
                    },
                    {
                        "xmlns", "w:profile:picture"
                    }

                }
            };
            await Query(node);
        }

        public async Task UpdateProfileStatus(string status)
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {
                        "to", S_WHATSAPP_NET
                    } ,
                    {
                        "type", "set"
                    },
                    {
                        "xmlns", "status"
                    }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "status",
                        content = Encoding.UTF8.GetBytes(status)
                    }
                }
            };
            await Query(node);
        }

        //TODO updateProfileName

        /// <summary>
        /// Baileys <c>fetchBlocklist</c>: the blocked jids. Also emits <c>blocklist.set</c> (declared in Baileys' event map, never emitted by
        /// v7 itself; it gives consumers the full list to seed from).
        /// </summary>
        public async Task<List<string>> FetchBlocklist()
        {
            var result = await Query(BlocklistUtils.BuildFetchBlocklistNode()).ConfigureAwait(false);
            var blocklist = BlocklistUtils.ParseBlocklist(result);
            EV.Emit(BaileysEvents.BlocklistSet, new BlocklistSet(blocklist));
            return blocklist;
        }

        /// <summary>Baileys <c>updateBlockStatus</c>: <paramref name="action"/> is <c>block</c> or <c>unblock</c>.</summary>
        public async Task UpdateBlockStatus(string jid, string action)
        {
            var node = await BlocklistUtils.BuildUpdateBlockStatusNodeAsync(jid, action, GetLidForPn, GetPnForLid).ConfigureAwait(false);
            await Query(node).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>getBusinessProfile</c> node (<c>w:biz</c>, <c>v=244</c>).</summary>
        internal static BinaryNode BuildGetBusinessProfileNode(string jid) => new()
        {
            tag = "iq",
            attrs = { ["to"] = "s.whatsapp.net", ["xmlns"] = "w:biz", ["type"] = "get" },
            content = new[]
            {
                new BinaryNode
                {
                    tag = "business_profile",
                    attrs = { ["v"] = "244" },
                    content = new[] { new BinaryNode { tag = "profile", attrs = { ["jid"] = jid } } },
                },
            },
        };

        /// <summary>Baileys <c>getBusinessProfile</c>: the business profile of <paramref name="jid"/>, or null when the response has no profile.</summary>
        public async Task<Types.Business.WABusinessProfile?> GetBusinessProfile(string jid)
        {
            var results = await Query(BuildGetBusinessProfileNode(jid)).ConfigureAwait(false);
            return BusinessUtils.ParseBusinessProfile(results);
        }

        //profilePictureUrl 

        public async Task<string> ProfilePictureUrl(string jid, ProfilePictureUrlType type = ProfilePictureUrlType.Preview)
        {
            jid = JidUtils.JidNormalizedUser(jid);
            var result = await Query(new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {"target", jid },
                    {"to", S_WHATSAPP_NET },
                    {"type", "get" },
                    {"xmlns", "w:profile:picture" }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "picture",
                        attrs =
                        {
                            {"type", type.ToString().ToLower() },
                            {"query", "url" }
                        }
                    }
                }
            });
            var child = GetBinaryNodeChild(result, "picture");
            //If it is null it means there is no url
            //resulting url is a url pointing to an already decrypted image
            return child?.getattr("url");
        }

        /// <summary>Baileys <c>createCallLink</c>: creates a WhatsApp call link (<c>"audio"</c> or <c>"video"</c>) and returns its token, or null when the response has none. <paramref name="startTime"/> (unix seconds) schedules the call.</summary>
        public async Task<string?> CreateCallLink(string type, long? startTime = null, TimeSpan? timeout = null)
        {
            var result = await QueryAsync(CallUtils.BuildCreateCallLinkStanza(GenerateMessageTag(), type, startTime), timeout).ConfigureAwait(false);
            return GetBinaryNodeChild(result, "link_create")?.getattr("token");
        }

        public void SendPresenceUpdate(WAPresence type, string toJid = "")
        {
            var me = Creds?.Me;
            if (type == WAPresence.Available || type == WAPresence.Unavailable)
            {
                // a presence without a name is encoded as a bare <presence/>, which the server reads as "available" (#3088)
                if (string.IsNullOrEmpty(me?.Name))
                {
                    Logger.Warn("no name present, ignoring presence update requests...");
                    return;
                }
                EV.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate() { IsOnline = type == WAPresence.Available });

                if (type == WAPresence.Available)
                {
                    SendUnifiedSession();
                }

                SendNode(new BinaryNode()
                {
                    tag = "presence",
                    attrs =
                    {
                        { "name", me?.Name ?? "" },
                        { "type" , type.ToString().ToLowerInvariant() }
                    }
                });
            }
            else
            {
                var childNode = new BinaryNode()
                {
                    tag = type == WAPresence.Recording ? "composing" : type.ToString().ToLowerInvariant(),
                };
                if (type == WAPresence.Recording)
                {
                    childNode = new BinaryNode()
                    {
                        tag = type == WAPresence.Recording ? "composing" : type.ToString().ToLowerInvariant(),
                        attrs = {
                            {"media" ,"audio" }
                        }
                    };
                }
                SendNode(new BinaryNode()
                {
                    tag = "chatstate",
                    attrs =
                    {
                        {"from", me?.ID ?? "" },
                        {"to", toJid}
                    },
                    content = new BinaryNode[] { childNode }
                });

            }
        }

       
        /// <summary>
        /// Baileys <c>presenceSubscribe</c>: for user jids the stored privacy token of the contact (<c>&lt;tctoken t=...&gt;</c>) is attached;
        /// groups and newsletters do not use tctokens.
        /// </summary>
        public async Task PresenceSubscribe(string toJid)
        {
            var normalizedToJid = JidUtils.JidNormalizedUser(toJid);
            var isUserJid = JidUtils.IsPnUser(normalizedToJid) || JidUtils.IsLidUser(normalizedToJid);
            var tcTokenContent = isUserJid
                ? await TcTokenUtils.BuildTcTokenFromJidAsync(Keys, normalizedToJid, GetLidForPn, time: SocketConfig.TimeProvider).ConfigureAwait(false)
                : null;

            await SendNodeAsync(new BinaryNode()
            {
                tag = "presence",
                attrs =
                {
                    { "to", toJid },
                    { "id", GenerateMessageTag() },
                    { "type", "subscribe" }
                },
                content = tcTokenContent
            }).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>getLIDForPN</c> (bound to the LID mapping store).</summary>
        protected Task<string?> GetLidForPn(string pn) => Repository.LidMapping.GetLidForPnAsync(pn);

        /// <summary>Baileys <c>getPNForLID</c>.</summary>
        protected Task<string?> GetPnForLid(string lid) => Repository.LidMapping.GetPnForLidAsync(lid);

        internal Task<bool> HandlePresenceUpdate(BinaryNode node)
        {
            PresenceData presence = null;
            var jid = node.getattr("from");
            var participant = node.getattr("participant") ?? jid;
            var tag = node.tag;

            if (SocketConfig.ShouldIgnoreJid(jid))
            {
                return Task.FromResult(false);
            }

            if (tag == "presence")
            {
                presence = new PresenceData()
                {
                    LastKnownPresence = node.getattr("type") == "unavailable" ? WAPresence.Unavailable : WAPresence.Available,
                    LastSeen = ulong.TryParse(node.getattr("last"), out var last) ? last : null
                };
            }
            else if (node.content is BinaryNode[] { Length: > 0 } children && children[0] != null && PresenceModel.TryMap(children[0].tag, out var type))
            {
                var firstChild = children[0];
                if (type == WAPresence.Paused)
                {
                    type = WAPresence.Available;
                }

                if (firstChild.getattr("media") == "audio")
                {
                    type = WAPresence.Recording;
                }
                presence = new PresenceData()
                {
                    LastKnownPresence = type
                };
            }
            else
            {
                Logger.Error(new { tag, node.attrs, node.content }, "recv invalid presence node");
            }

            if (presence != null)
            {
                EV.Emit(EmitType.Update, new PresenceModel()
                {
                    ID = jid,
                    Presences =
                    {
                        { participant, presence }
                    }
                });
            }
            return Task.FromResult(true);
        }


        /// <summary>
        /// Baileys <c>appPatch</c>: syncs the patch's collection, posts the patch at the synced version, saves the new state and emits the mutation
        /// (when <see cref="SocketConfig.EmitOwnEvents"/>). Fails with Boom 409 when the collection could not be synchronized, 428 when the connection closed meanwhile.
        /// </summary>
        public async Task AppPatch(WAPatchCreate patch)
        {
            var onMutation = NewAppStateChunkHandler(false);
            await EV.CreateBufferedFunction(() => appState.PatchAsync(patch, Creds?.MyAppStateKeyId, SocketConfig.EmitOwnEvents, onMutation))().ConfigureAwait(false);
            // with own events the handler above applied it; WhatsApp Web drops the secrets of our own deletes either way
            if (!SocketConfig.EmitOwnEvents) await MessageSecretStore.ApplySyncAction(AppStateSyncer.RoundTrip(patch)).ConfigureAwait(false);
        }

        //private async Task FetchAbt()
        //{
        //    var abtNode = new BinaryNode()
        //    {
        //        tag = "iq",
        //        attrs =
        //        {
        //            {"to", S_WHATSAPP_NET },
        //            {"xmlns", "abt" },
        //            {"type", "get" }
        //        },
        //        content = new BinaryNode[]
        //        {
        //            new BinaryNode()
        //            {
        //                tag = "props",
        //                attrs =
        //                {
        //                    {"protocol","1" }
        //                }
        //            }
        //        }

        //    };
        //    abtNode = await Query(abtNode);
        //    var propsNode = GetBinaryNodeChild(abtNode, "props");

        //    if (propsNode != null)
        //    {
        //        var props = ReduceBinaryNodeToDictionary(propsNode, "prop");
        //    }
        //}

        /// <summary>Cached privacy categories (Baileys <c>privacySettings</c>); dropped when the connection closes.</summary>
        internal Dictionary<string, string>? privacySettings;

        /// <summary>Baileys <c>fetchPrivacySettings</c>: the privacy categories (name to value), fetched once per connection unless <paramref name="force"/>.</summary>
        public async Task<Dictionary<string, string>> FetchPrivacySettings(bool force = false)
        {
            if (privacySettings == null || force)
            {
                var fetchPrivacySettings = new BinaryNode()
                {
                    tag = "iq",
                    attrs =
                {
                    {"xmlns", "privacy" },
                    {"to", S_WHATSAPP_NET },
                    {"type", "get" }
                },
                    content = new BinaryNode[]
                    {
                    new BinaryNode()
                    {
                        tag = "privacy",
                        attrs ={ }

                    }
                    }

                };
                var result = await Query(fetchPrivacySettings);
                privacySettings = ParsePrivacySettings(result);
            }

            return privacySettings;
        }

        /// <summary>The <c>privacy</c> child of a privacy query result as category name to value; Boom 502 when the child is missing.</summary>
        internal static Dictionary<string, string> ParsePrivacySettings(BinaryNode result)
        {
            var privacyNode = GetBinaryNodeChild(result, "privacy");
            if (privacyNode == null) throw new Boom("missing privacy settings in query response", new BoomData(502));
            return ReduceBinaryNodeToDictionary(privacyNode, "category");
        }

        internal ServerProps ServerProps { get; } = new ServerProps();

        private async Task<Dictionary<string, string>> FetchProps()
        {
            var resultNode = await Query(ServerProps.BuildPropsQuery(Creds?.LastPropHash));
            var propsNode = GetBinaryNodeChild(resultNode, "props");

            Dictionary<string, string> props = new Dictionary<string, string>();

            if (propsNode != null)
            {
                if (Creds != null && propsNode.attrs.TryGetValue("hash", out var hash) && !string.IsNullOrEmpty(hash))
                {
                    Creds.LastPropHash = hash;
                    EV.Emit(EmitType.Update, Creds);
                }
                props = ReduceBinaryNodeToDictionary(propsNode, "prop");
            }

            ServerProps.Apply(props);
            Logger.Debug($"Fetched Props ({props.Count}), privacyTokenOn1to1={ServerProps.PrivacyTokenOn1to1}, profilePicPrivacyToken={ServerProps.ProfilePicPrivacyToken}, lidTrustedTokenIssueToLid={ServerProps.LidTrustedTokenIssueToLid}");
            return props;
        }


        public Task ChatModify(ChatModification modification, string jid)
        {
            var patch = ChatModificationToAppPatch(modification, jid);
            return AppPatch(patch);
        }

        private WAPatchCreate ChatModificationToAppPatch(ChatModification modification, string jid)
            => BuildAppPatch(modification, jid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        /// <summary>Baileys <c>chatModificationToAppPatch</c>; <paramref name="timestampMs"/> is the <c>Date.now()</c> it stamps on the SyncActionValue.</summary>
        internal static WAPatchCreate BuildAppPatch(ChatModification modification, string jid, long timestampMs)
        {
            WAPatchCreate patch;
            if (modification is MuteChatModification mute)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        MuteAction = new SyncActionValue.Types.MuteAction()
                        {
                            Muted = mute.Mute.GetValueOrDefault(0) != 0,
                        },
                    },
                    Index = ["mute", jid],
                    Type = "regular_high",
                    ApiVersion = 2,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
                // Baileys: muteEndTimestamp: mod.mute || undefined (absent when unmuting)
                if (mute.Mute.GetValueOrDefault(0) != 0) patch.SyncAction.MuteAction.MuteEndTimestamp = mute.Mute!.Value;
            }
            else if (modification is ArchiveChatModification archive)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        ArchiveChatAction = new SyncActionValue.Types.ArchiveChatAction()
                        {
                            Archived = archive.Archive,
                            MessageRange = GetMessageRange(archive.LastMessages)
                        }
                    },
                    Index = ["archive", jid],
                    Type = "regular_low",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is MarkReadChatModification markRead)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        MarkChatAsReadAction = new SyncActionValue.Types.MarkChatAsReadAction()
                        {
                            Read = markRead.MarkRead,
                            MessageRange = GetMessageRange(markRead.LastMessages)
                        }
                    },
                    Index = ["markChatAsRead", jid],
                    Type = "regular_low",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is ClearChatModification clear)
            {
                var key = clear.LastMessages[0];
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        DeleteMessageForMeAction = new SyncActionValue.Types.DeleteMessageForMeAction()
                        {
                            DeleteMedia = false,
                            MessageTimestamp = key.MessageTimestamp
                        }
                    },
                    Index = ["deleteMessageForMe", jid, key.Key.Id, key.Key.FromMe ? "1" : "0", "0"],
                    Type = "regular_high",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is PinChatModification pin)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        PinAction = new SyncActionValue.Types.PinAction()
                        {
                            Pinned = pin.Pin
                        }
                    },
                    Index = ["pin_v1", jid],
                    Type = "regular_low",
                    ApiVersion = 5,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is StarChatModification star)
            {
                var key = star.Messages[0];
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        StarAction = new SyncActionValue.Types.StarAction()
                        {
                            Starred = star.Star
                        }
                    },
                    Index = ["star", jid, key.ID, key.FromMe ? "1" : "0", "0"],
                    Type = "regular_low",
                    ApiVersion = 2,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is DeleteChatModification delete)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        DeleteChatAction = new SyncActionValue.Types.DeleteChatAction()
                        {
                            MessageRange = GetMessageRange(delete.LastMessages)
                        }
                    },
                    Index = ["deleteChat", jid, "1"],
                    Type = "regular_high",
                    ApiVersion = 6,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is PushNameChatModification push)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        PushNameSetting = new SyncActionValue.Types.PushNameSetting()
                        {
                            Name = push.PushNameSetting
                        }
                    },
                    Index = ["setting_pushName"],
                    Type = "critical_block",
                    ApiVersion = 1,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is AddLabelChatModification addLabel)
            {
                var label = new SyncActionValue.Types.LabelEditAction()
                {
                    Name = addLabel.AddLabel.Name,
                    Color = addLabel.AddLabel.Color,
                    Deleted = addLabel.AddLabel.Deleted,
                };
                if (addLabel.AddLabel.PredefinedId.HasValue) label.PredefinedId = addLabel.AddLabel.PredefinedId.Value;
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue() { LabelEditAction = label },
                    Index = ["label_edit", addLabel.AddLabel.Id],
                    Type = "regular",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is AddChatLabelChatModification addchat)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction()
                        {
                            Labeled = true
                        }
                    },
                    Index = [LabelAssociationType.Chat, addchat.AddChatLabel.LabelID, jid],
                    Type = "regular",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is RemoveChatLabelChatModification removechat)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction()
                        {
                            Labeled = false
                        }
                    },
                    Index = [LabelAssociationType.Chat, removechat.RemoveChatLabel.LabelID, jid],
                    Type = "regular",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is GroupHistoryToggleChatModification groupHistoryToggle)
            {
                // WAWebGroupHistoryToggleSync.getGroupHistoryToggleMutation
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        GroupHistoryToggleAction = new SyncActionValue.Types.GroupHistoryToggleAction()
                        {
                            GroupHistoryToggleMode = groupHistoryToggle.GroupHistoryToggle
                                ? SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On
                                : SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off
                        }
                    },
                    Index = [GroupHistoryToggleIndex.Action, jid],
                    Type = "regular_low",
                    ApiVersion = 1,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is AddMessageLabelChatModification addmessage)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction()
                        {
                            Labeled = true
                        }
                    },
                    Index = [LabelAssociationType.Message, addmessage.AddMessageLabel.LabelID, jid, addmessage.AddMessageLabel.MessageID, "0", "0"],
                    Type = "regular",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else if (modification is RemoveMessageLabelChatModification removemessage)
            {
                patch = new WAPatchCreate()
                {
                    SyncAction = new SyncActionValue()
                    {
                        LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction()
                        {
                            Labeled = false
                        }
                    },
                    Index = [LabelAssociationType.Message, removemessage.RemoveMessageLabel.LabelID, jid, removemessage.RemoveMessageLabel.MessageID, "0", "0"],
                    Type = "regular",
                    ApiVersion = 3,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
            }
            else
            {
                throw new NotSupportedException($"{modification.GetType().FullName} is not supported");
            }

            // Baileys: patch.syncAction.timestamp = Date.now(); WhatsApp expects every SyncActionValue to carry it
            patch.SyncAction.Timestamp = timestampMs;

            return patch;
        }

        private static SyncActionValue.Types.SyncActionMessageRange GetMessageRange(List<MinimalMessage> lastMessages)
        {
            var messageRange = new SyncActionValue.Types.SyncActionMessageRange();

            var lastMessage = lastMessages.LastOrDefault();
            if (lastMessage != null) messageRange.LastMessageTimestamp = lastMessage.MessageTimestamp;
            foreach (var m in lastMessages)
            {
                if (m.Key?.Id == null || m.Key?.RemoteJid == null)
                {
                    throw new Boom("Incomplete key", new BoomData(400));
                }

                if (JidUtils.IsJidGroup(m.Key.RemoteJid) && !m.Key.FromMe && string.IsNullOrEmpty(m.Key.Participant))
                {
                    throw new Boom("Expected not from me message to have participant", new BoomData(400));
                }
                if (m.MessageTimestamp == 0)
                {
                    throw new Boom("Missing timestamp in last message list", new BoomData(400));
                }

                if (!string.IsNullOrEmpty(m.Key.Participant))
                {
                    m.Key.Participant = JidUtils.JidNormalizedUser(m.Key.Participant);
                }
                messageRange.Messages.Add(new SyncActionValue.Types.SyncActionMessage()
                {
                    Key = m.Key,
                    // Baileys passes the MinimalMessage as a SyncActionMessage, so its messageTimestamp never reaches the wire: key only
                });
            }

            return messageRange;
        }

        //TODO: chatModify
        //TODO: star
        /// <summary>Baileys <c>addLabel</c>: creates or edits a label (an app state <c>label_edit</c> mutation).</summary>
        public Task AddLabel(string jid, LabelActionBody label) => ChatModify(new AddLabelChatModification { AddLabel = label }, jid);

        /// <summary>Baileys <c>addChatLabel</c>.</summary>
        public Task AddChatLabel(string jid, string labelId) => ChatModify(new AddChatLabelChatModification { AddChatLabel = new ChatLabelAssociationActionBody { LabelID = labelId } }, jid);

        /// <summary>Baileys <c>removeChatLabel</c>.</summary>
        public Task RemoveChatLabel(string jid, string labelId) => ChatModify(new RemoveChatLabelChatModification { RemoveChatLabel = new ChatLabelAssociationActionBody { LabelID = labelId } }, jid);

        /// <summary>Baileys <c>addMessageLabel</c>.</summary>
        public Task AddMessageLabel(string jid, string messageId, string labelId) => ChatModify(new AddMessageLabelChatModification { AddMessageLabel = new MessageLabelAssociationActionBody { MessageID = messageId, LabelID = labelId } }, jid);

        /// <summary>Baileys <c>removeMessageLabel</c>.</summary>
        public Task RemoveMessageLabel(string jid, string messageId, string labelId) => ChatModify(new RemoveMessageLabelChatModification { RemoveMessageLabel = new MessageLabelAssociationActionBody { MessageID = messageId, LabelID = labelId } }, jid);

        private async Task ExecuteInitQueries()
        {
            //await FetchAbt();
            //await GetUserTos();
            //await GetUserDisclosures();
            await Task.WhenAll(FetchProps(), FetchBlocklist(), FetchPrivacySettings());
        }

        private async Task GetUserDisclosures()
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {"to", S_WHATSAPP_NET },
                    {"type", "get" },
                    {"xmlns","tos" }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "get_user_disclosures",
                        attrs =
                        {
                            {"t",DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString() }
                        }
                    }
                }
            };
            var result = await Query(node);
            var notice = GetBinaryNodeChildren(result, "notice");
        }

        private async Task GetUserTos()
        {
            var node = new BinaryNode()
            {
                tag = "iq",
                attrs =
                {
                    {"to", S_WHATSAPP_NET },
                    {"type", "get" },
                    {"xmlns","tos" }
                },
                content = new BinaryNode[]
                {
                    new BinaryNode()
                    {
                        tag = "request",
                        content = new BinaryNode[]
                        {
                            new BinaryNode()
                            {
                                tag = "notice",
                                attrs =
                                {
                                    {"id","20230901" },
                                }
                            },
                            new BinaryNode()
                            {
                                tag = "notice",
                                attrs =
                                {
                                    {"id","20230902" },
                                }
                            },
                            new BinaryNode()
                            {
                                tag = "notice",
                                attrs =
                                {
                                    {"id","20240216" },
                                }
                            },
                            new BinaryNode()
                            {
                                tag = "notice",
                                attrs =
                                {
                                    {"id","20231027" },
                                }
                            }
                        }
                    }
                }
            };
            var result = await Query(node);
            var tos = GetBinaryNodeChild(result, "tos");
            var notices = GetBinaryNodeChildren(tos, "notice");
        }

        #endregion
    }
}
