using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>chats.ts</c> app-state sync: <c>syncAppStateCollection</c>, <c>resyncAppState</c> and <c>appPatch</c>.
    /// <list type="bullet">
    /// <item>Each collection is synced under a per-collection lock that is held across sync and commit, so a patch and a resync of the same collection never interleave.</item>
    /// <item>Every page is committed to the key store right after it was applied (no outer key transaction), so an aborted sync keeps what it finished.</item>
    /// <item>A reconnect (<see cref="InvalidateConnection"/>) invalidates unfinished work: a page that was in flight is discarded and the loop stops.</item>
    /// </list>
    /// </summary>
    internal sealed class AppStateSyncer
    {
        private readonly ISignalKeyStore keys;
        private readonly Func<BinaryNode, Task<BinaryNode>> query;
        private readonly ILogger logger;
        private readonly AppStateMacVerification verification;
        private readonly Func<bool> isOpen;
        private readonly Func<string?> getMediaHost;
        private readonly BlockedCollections blocked;
        private readonly ProcessingMutex collectionLock = new();
        private readonly HttpClient? httpClient;
        private int connection;

        /// <summary>Test hook: the AES IV for outgoing patches (null draws a random one).</summary>
        internal byte[]? FixedIv { get; set; }

        public AppStateSyncer(ISignalKeyStore keys, Func<BinaryNode, Task<BinaryNode>> query, ILogger logger, AppStateMacVerification verification,
            Func<bool> isOpen, Func<string?> getMediaHost, BlockedCollections blocked, HttpClient? httpClient = null)
        {
            this.keys = keys;
            this.query = query;
            this.logger = logger;
            this.verification = verification;
            this.isOpen = isOpen;
            this.getMediaHost = getMediaHost;
            this.blocked = blocked;
            this.httpClient = httpClient;
        }

        /// <summary>Baileys <c>appStateConnection</c>: the current connection generation.</summary>
        public int Connection => Volatile.Read(ref connection);

        /// <summary>Called when the connection ends (Baileys <c>appStateConnection += 1</c>): work started on an earlier connection stops and discards unfinished pages.</summary>
        public void InvalidateConnection() => Interlocked.Increment(ref connection);

        /// <summary>Baileys <c>isAppStateConnectionActive</c>.</summary>
        public bool IsConnectionActive(int generation) => generation == Connection && isOpen();

        /// <summary>Baileys <c>appStateQuery</c>: one collection request; a collection-level error is surfaced as a 502 <see cref="Boom"/>.</summary>
        private async Task<BinaryNode> AppStateQuery(BinaryNode collection)
        {
            var reply = await query(new BinaryNode()
            {
                tag = "iq",
                attrs = new Dictionary<string, string>
                {
                    { "to", Constants.S_WHATSAPP_NET },
                    { "xmlns", "w:sync:app:state" },
                    { "type", "set" },
                },
                content = new BinaryNode[] { new BinaryNode("sync", collection) },
            }).ConfigureAwait(false);

            var response = GetBinaryNodeChild(GetBinaryNodeChild(reply, "sync"), "collection");
            if (response?.getattr("type") == "error")
            {
                AssertNodeErrorFree(response);
                throw new Boom("app-state collection request failed", new BoomData(502));
            }
            return reply;
        }

        private async Task<LTHashState> ReadAppState(string name)
            => await keys.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, name).ConfigureAwait(false) ?? new LTHashState();

        private async Task SaveAppState(string name, LTHashState state)
            => await keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, name, state).ConfigureAwait(false);

        /// <summary>
        /// Baileys <c>syncAppStateCollection</c>: pulls pages of one collection until it is complete. The caller holds the collection lock.
        /// Returns the final state, or null when the sync was abandoned (connection ended, gave up, or blocked on a missing key).
        /// The mutations of the pages that were committed are passed to <paramref name="onMutation"/> when the sync ends, also on failure.
        /// </summary>
        internal async Task<LTHashState?> SyncCollectionAsync(string name, int generation, Action<ChatMutation> onMutation)
        {
            var state = await ReadAppState(name).ConfigureAwait(false);
            var initialVersion = (ulong)state.Version;
            var mutations = new ChatMutationMap();
            var attempts = 0;

            try
            {
                while (IsConnectionActive(generation))
                {
                    try
                    {
                        var reply = await AppStateQuery(new BinaryNode("collection")
                        {
                            attrs = new Dictionary<string, string>
                            {
                                { "name", name },
                                { "version", state.Version.ToString() },
                                // a snapshot when syncing from scratch, and on any retry (recovers from corrupted local state, e.g. an LTHash mismatch)
                                { "return_snapshot", (attempts > 0 || state.Version == 0) ? "true" : "false" },
                            }
                        }).ConfigureAwait(false);

                        var pages = await ChatUtils.ExtractSyncedPatches(reply, getMediaHost(), httpClient).ConfigureAwait(false);
                        if (!pages.TryGetValue(name, out var page))
                        {
                            throw new Boom("missing app-state collection in query response", new BoomData(502));
                        }

                        var next = await ApplyPage(name, page, state, initialVersion).ConfigureAwait(false);
                        if (!IsConnectionActive(generation))
                        {
                            // the page belongs to a connection that ended: discard it
                            return null;
                        }

                        if (page.HasMorePatches && next.state.Version <= state.Version)
                        {
                            throw new Boom("app-state pagination did not advance", new BoomData(502));
                        }

                        if (page.Snapshot != null || page.Patches.Count > 0)
                        {
                            await SaveAppState(name, next.state).ConfigureAwait(false);
                            state = next.state;
                            mutations.Assign(next.mutationMap);
                            logger.Info($"synced {name} to v{state.Version}");
                        }

                        attempts = 0;
                        if (!page.HasMorePatches)
                        {
                            blocked.Remove(name);
                            return state;
                        }

                        logger.Info($"{name} has more patches...");
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        if (!IsConnectionActive(generation))
                        {
                            return null;
                        }

                        attempts++;
                        logger.Warn(new { name, attempts, version = state.Version, error = error.Message }, "app-state page failed");
                        if (!AppStateRecovery.IsAppStateSyncIrrecoverable(error, attempts))
                        {
                            continue;
                        }

                        if (AppStateRecovery.IsMissingKeyError(error))
                        {
                            // WA Web "Blocked": parked until an APP_STATE_SYNC_KEY_SHARE arrives
                            blocked.Add(name);
                        }
                        return null;
                    }
                }

                return null;
            }
            finally
            {
                foreach (var key in mutations)
                {
                    onMutation(mutations[key]);
                }
            }
        }

        private async Task<(LTHashState state, ChatMutationMap mutationMap)> ApplyPage(string name, SyncPatchesResult page, LTHashState initial, ulong initialVersion)
        {
            var state = initial;
            var mutationMap = new ChatMutationMap();
            var host = getMediaHost();

            if (page.Snapshot != null)
            {
                var decoded = await ChatUtils.DecodeSyncdSnapshot(name, page.Snapshot, keys, initialVersion, logger, verification.Snapshot).ConfigureAwait(false);
                state = decoded.state;
                mutationMap.Assign(decoded.mutationMap);
            }

            if (page.Patches.Count > 0)
            {
                var decoded = await ChatUtils.DecodePatches(name, page.Patches, state, keys, initialVersion, logger, verification.Patch, host, httpClient).ConfigureAwait(false);
                state = decoded.state;
                mutationMap.Assign(decoded.mutationMap);
            }

            return (state, mutationMap);
        }

        /// <summary>Baileys <c>resyncAppState</c>: syncs the collections one after another, each under its collection lock.</summary>
        internal async Task ResyncAsync(IEnumerable<string> collections, Action<ChatMutation> onMutation)
        {
            var generation = Connection;
            foreach (var name in collections.Distinct())
            {
                if (!IsConnectionActive(generation))
                {
                    return;
                }
                await collectionLock.RunAsync(name, () => SyncCollectionAsync(name, generation, onMutation)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Baileys <c>appPatch</c>: syncs the collection (under its lock, no key transaction), posts one patch on top of the synced version,
        /// saves the new state and hands the mutation, round-tripped through the wire format, to <paramref name="onMutation"/> when <paramref name="emitOwnEvents"/>.
        /// </summary>
        internal async Task PatchAsync(WAPatchCreate create, string? myAppStateKeyId, bool emitOwnEvents, Action<ChatMutation> onMutation)
        {
            if (string.IsNullOrEmpty(myAppStateKeyId))
            {
                throw new Boom("App state key not present!", new BoomData(400));
            }

            var name = create.Type;
            var generation = Connection;
            void AssertConnection()
            {
                if (!IsConnectionActive(generation))
                {
                    throw new Boom("Connection Closed", new BoomData(DisconnectReason.ConnectionClosed));
                }
            }

            await collectionLock.RunAsync(name, async () =>
            {
                // mutations of the sync itself are applied as with a regular resync
                var initial = await SyncCollectionAsync(name, generation, onMutation).ConfigureAwait(false);
                AssertConnection();
                if (initial == null)
                {
                    throw new Boom("app-state collection is not synchronized", new BoomData(409));
                }

                var (patch, state) = await ChatUtils.EncodeSyncdPatch(create, myAppStateKeyId, initial, keys, FixedIv).ConfigureAwait(false);
                AssertConnection();

                await AppStateQuery(new BinaryNode("collection", new BinaryNode("patch") { content = patch.ToByteArray() })
                {
                    attrs = new Dictionary<string, string>
                    {
                        { "name", name },
                        { "version", initial.Version.ToString() },
                        { "return_snapshot", "false" },
                    }
                }).ConfigureAwait(false);
                await SaveAppState(name, state).ConfigureAwait(false);

                if (emitOwnEvents)
                {
                    onMutation(RoundTrip(create));
                }
            }).ConfigureAwait(false);
        }

        /// <summary>The mutation as the other side sees it: the SyncActionData encoded to the wire format and decoded again.</summary>
        internal static ChatMutation RoundTrip(WAPatchCreate create)
        {
            var data = new SyncActionData
            {
                Index = ByteString.CopyFrom(System.Text.Encoding.UTF8.GetBytes(ChatUtils.SerializeIndex(create.Index))),
                Value = create.SyncAction,
                Version = (int)create.ApiVersion,
            };
            return new ChatMutation { Index = create.Index, SyncAction = SyncActionData.Parser.ParseFrom(data.ToByteArray()) };
        }
    }
}
