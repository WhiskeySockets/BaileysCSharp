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
            }
        }

        protected ProcessingMutex processingMutex;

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
            PlaceholderResends = config.PlaceholderResendCache ?? new PlaceholderResendCache(config.TimeProvider);
            TcTokens = new TcTokenIndex(Keys, Logger, SocketConfig.TimeProvider);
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
                    blockedCollections.Clear();
                    privacySettings = null;
                    syncState.HandleConnectionUpdate(e);
                    return;
                }

                if (e.Connection == WAConnectionState.Open)
                {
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
                await ProcessMessageUtil.ProcessMessage(msg, shouldProcessHistoryMsg, Creds, Keys, StateReader, EV, Logger, Repository, PlaceholderResends, key => SocketConfig.GetMessage(key, CancellationToken.None));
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

        protected async Task ResyncAppState(string[] collections, bool isInitialSync)
        {
            var initialVersionMap = new Dictionary<string, ulong>();
            var collectionsToHandle = new HashSet<string>(collections);
            var attemptsMap = new Dictionary<string, int>();
            // collections that failed and need a full snapshot on retry (WA Web: ErrorFatal -> force snapshot)
            var forceSnapshotCollections = new HashSet<string>();

            ChatMutationMap globalMutationMap = new ChatMutationMap();

            // the whole sync runs in one key-store transaction (Baileys resyncAppState): version states and keys are committed together
            await Keys.TransactionAsync(async () =>
            {
                // keep executing till all collections are done: a single request may not return all patches (has_more_patches)
                while (collectionsToHandle.Count > 0)
                {
                    var states = new Dictionary<string, LTHashState>();
                    var nodes = new List<BinaryNode>();
                    foreach (var name in collectionsToHandle)
                    {
                        var state = await Keys.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, name).ConfigureAwait(false);
                        if (state != null)
                        {
                            initialVersionMap.TryAdd(name, (ulong)state.Version);
                        }
                        else
                        {
                            state = new LTHashState();
                        }
                        states[name] = state;

                        var shouldForceSnapshot = forceSnapshotCollections.Remove(name);
                        Logger.Info($"resyncing {name} from v{state.Version}{(shouldForceSnapshot ? " (forcing snapshot)" : "")}");

                        nodes.Add(new BinaryNode("collection")
                        {
                            attrs = new Dictionary<string, string>
                            {
                                { "name", name },
                                { "version", state.Version.ToString() },
                                // snapshot when syncing from scratch or forcing after a failed attempt
                                { "return_snapshot", (shouldForceSnapshot || state.Version == 0) ? "true" : "false" }
                            }
                        });
                    }

                    var query = new BinaryNode()
                    {
                        tag = "iq",
                        attrs = new Dictionary<string, string>
                        {
                            {"to",Constants.S_WHATSAPP_NET },
                            {"xmlns","w:sync:app:state" },
                            {"type","set" }
                        },
                        content = new BinaryNode[]
                        {
                            new BinaryNode()
                            {
                                tag = "sync",
                                content = nodes.ToArray()
                            }
                        }
                    };

                    var result = await Query(query).ConfigureAwait(false);

                    // extract from binary node
                    var decoded = await ExtractSyncedPatches(result).ConfigureAwait(false);
                    foreach (var keyPair in decoded)
                    {
                        var name = keyPair.Key;
                        var item = keyPair.Value;
                        if (!states.TryGetValue(name, out var currentState))
                        {
                            continue;
                        }
                        var initialVersion = initialVersionMap.GetValueOrDefault(name);

                        try
                        {
                            if (item.Snapshot != null)
                            {
                                var decodedSnapshot = await DecodeSyncdSnapshot(name, item.Snapshot, Keys, initialVersion, Logger, SocketConfig.AppStateMacVerification.Snapshot).ConfigureAwait(false);

                                currentState = decodedSnapshot.state;
                                states[name] = currentState;
                                Logger.Info($"restored state of {name} from snapshot to v{currentState.Version} with mutations");
                                globalMutationMap.Assign(decodedSnapshot.mutationMap);
                                await Keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, name, currentState).ConfigureAwait(false);
                            }

                            // only process if there are syncd patches
                            if (item.Patches.Count > 0)
                            {
                                var decodePatches = await DecodePatches(name, item.Patches, currentState, Keys, initialVersion, Logger, SocketConfig.AppStateMacVerification.Patch).ConfigureAwait(false);

                                await Keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, name, decodePatches.state).ConfigureAwait(false);

                                Logger.Info($"synced {name} to v{decodePatches.state.Version}");
                                initialVersionMap[name] = (ulong)decodePatches.state.Version;
                                globalMutationMap.Assign(decodePatches.mutationMap);
                            }

                            if (item.HasMorePatches)
                            {
                                Logger.Info($"{name} has more patches...");
                            }
                            else
                            {
                                // collection is done with sync
                                collectionsToHandle.Remove(name);
                            }
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            attemptsMap.TryGetValue(name, out var previousAttempts);
                            var attempts = attemptsMap[name] = previousAttempts + 1;
                            var logData = new { name, attempt = attempts, version = currentState.Version, error = error.Message };

                            switch (AppStateRecovery.Classify(error, attempts))
                            {
                                case AppStateFailureAction.Block:
                                    // WA Web treats missing keys as "Blocked": park the collection until the key arrives via APP_STATE_SYNC_KEY_SHARE
                                    Logger.Warn(logData, $"{name} blocked on missing key from v{currentState.Version}, parking after {attempts} attempts");
                                    blockedCollections.Add(name);
                                    collectionsToHandle.Remove(name);
                                    break;
                                case AppStateFailureAction.GiveUp:
                                    Logger.Warn(logData, $"failed to sync {name} from v{currentState.Version}, giving up");
                                    collectionsToHandle.Remove(name);
                                    break;
                                default:
                                    // force a full snapshot on retry to recover from corrupted local state (e.g. LTHash MAC mismatch)
                                    // or from a missing key that a snapshot may not need
                                    Logger.Info(logData, $"failed to sync {name} from v{currentState.Version}, forcing snapshot retry");
                                    forceSnapshotCollections.Add(name);
                                    break;
                            }
                        }
                    }
                }
            }, Creds?.Me?.ID ?? "resync-app-state").ConfigureAwait(false);

            var onMutation = NewAppStateChunkHandler(isInitialSync);
            foreach (var key in globalMutationMap)
            {
                onMutation(globalMutationMap[key]);
            }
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
                ProcessSyncAction(syncAction, EV, Creds, isInitialSync ? Creds.AccountSettings : null, StateReader, Logger);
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
                if (me?.Name == null)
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

        private Task<bool> HandlePresenceUpdate(BinaryNode node)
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
                    LastSeen = node.getattr("last") != "deny" ? Convert.ToUInt32(node.getattr("last")) : null
                };
            }
            else if (node.content is BinaryNode[] children)
            {
                var firstChild = children[0];
                var type = PresenceModel.Map(firstChild.tag);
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


        public void AppPatch(WAPatchCreate patch)
        {
            var name = patch.Type;
            var myAppStateKeyId = Creds?.MyAppStateKeyId;
            if (myAppStateKeyId == null)
            {
                throw new Boom("App state key not present!", new BoomData(400));
            }

            //TODO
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
                var privacyNode = (result.content as BinaryNode[])?.FirstOrDefault();
                if (privacyNode == null) return new Dictionary<string, string>();
                privacySettings = ReduceBinaryNodeToDictionary(privacyNode, "category");
            }

            return privacySettings;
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


        public void ChatModify(ChatModification modification, string jid)
        {
            var patch = ChatModificationToAppPatch(modification, jid);
            AppPatch(patch);
        }

        private WAPatchCreate ChatModificationToAppPatch(ChatModification modification, string jid)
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
                            Muted = mute.Mute > 0,
                            MuteEndTimestamp = mute.Mute.GetValueOrDefault(0)
                        },
                    },
                    Index = ["mute", jid],
                    Type = "regular_high",
                    ApiVersion = 2,
                    Operation = SyncdMutation.Types.SyncdOperation.Set,
                };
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
                    Index = ["pin_v1", jid, key.ID, key.FromMe ? "1" : "0", "0"],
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

            return patch;
        }

        private SyncActionValue.Types.SyncActionMessageRange GetMessageRange(List<MinimalMessage> lastMessages)
        {
            var messageRange = new SyncActionValue.Types.SyncActionMessageRange();

            var lastMessage = lastMessages.LastOrDefault();
            messageRange.LastMessageTimestamp = lastMessage.MessageTimestamp;
            foreach (var m in lastMessages)
            {
                if (m.Key?.Id == null || m.Key?.RemoteJid == null)
                {
                    throw new Boom("Incomplete key", new BoomData(400));
                }

                if (JidUtils.IsJidGroup(m.Key.RemoteJid) && !m.Key.FromMe && m.Key.Participant != null)
                {
                    throw new Boom("Expected not from me message to have participant", new BoomData(400));
                }
                if (lastMessage?.MessageTimestamp == null || lastMessage.MessageTimestamp == 0)
                {
                    throw new Boom("Missing timestamp in last message list", new BoomData(400));
                }

                if (m.Key.Participant != null)
                {
                    m.Key.Participant = JidUtils.JidNormalizedUser(m.Key.Participant);
                }
                messageRange.Messages.Add(new SyncActionValue.Types.SyncActionMessage()
                {
                    Key = m.Key,
                    Timestamp = m.MessageTimestamp
                });
            }

            return messageRange;
        }

        //TODO: chatModify
        //TODO: star
        /// <summary>Baileys <c>addLabel</c>: creates or edits a label (an app state <c>label_edit</c> mutation).</summary>
        public void AddLabel(string jid, LabelActionBody label) => ChatModify(new AddLabelChatModification { AddLabel = label }, jid);

        /// <summary>Baileys <c>addChatLabel</c>.</summary>
        public void AddChatLabel(string jid, string labelId) => ChatModify(new AddChatLabelChatModification { AddChatLabel = new ChatLabelAssociationActionBody { LabelID = labelId } }, jid);

        /// <summary>Baileys <c>removeChatLabel</c>.</summary>
        public void RemoveChatLabel(string jid, string labelId) => ChatModify(new RemoveChatLabelChatModification { RemoveChatLabel = new ChatLabelAssociationActionBody { LabelID = labelId } }, jid);

        /// <summary>Baileys <c>addMessageLabel</c>.</summary>
        public void AddMessageLabel(string jid, string messageId, string labelId) => ChatModify(new AddMessageLabelChatModification { AddMessageLabel = new MessageLabelAssociationActionBody { MessageID = messageId, LabelID = labelId } }, jid);

        /// <summary>Baileys <c>removeMessageLabel</c>.</summary>
        public void RemoveMessageLabel(string jid, string messageId, string labelId) => ChatModify(new RemoveMessageLabelChatModification { RemoveMessageLabel = new MessageLabelAssociationActionBody { MessageID = messageId, LabelID = labelId } }, jid);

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
