using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>
    /// App-state decode resilience (chat-utils decodeSyncdMutations), per-collection sync (chats.ts syncAppStateCollection / resyncAppState),
    /// appPatch, and the media host used for external app-state blobs and history (Baileys media_conn host).
    /// </summary>
    public class AppStateSyncTests
    {
        private static ILogger Log => new DefaultLogger { Level = LogLevel.Fatal };
        private static readonly byte[] KeyId = [1, 2, 3, 4];
        private static readonly string KeyIdB64 = Convert.ToBase64String(KeyId);
        private static readonly byte[] KeyData = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        private static readonly AppStateMacVerification Verify = new() { Patch = true, Snapshot = true };

        private static async Task<InMemorySignalKeyStore> KeysWithKey()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.AppStateSyncKey, KeyIdB64, new Message.Types.AppStateSyncKeyData { KeyData = ByteString.CopyFrom(KeyData) });
            return keys;
        }

        private static WAPatchCreate Mute(string jid = "27123456789@s.whatsapp.net", bool muted = true) => new()
        {
            SyncAction = new SyncActionValue { MuteAction = new SyncActionValue.Types.MuteAction { Muted = muted, MuteEndTimestamp = 1_900_000_000 } },
            Index = ["mute", jid],
            Type = WAPatchName.RegularHigh,
            ApiVersion = 2,
            Operation = SyncdMutation.Types.SyncdOperation.Set,
        };

        private static int Count(ChatMutationMap map) => map.Count();

        // ------------------------------------------------------------------------------------ item 2: decode resilience

        private static (SyncdMutation mutation, byte[] valueMac, byte[] indexMac) Record(byte[] indexForMac, byte[] plain)
        {
            var k = ChatUtils.MutationKeys(KeyData);
            var iv = RandomNumberGenerator.GetBytes(16);
            var enc = iv.Concat(CryptoUtils.EncryptAesCbc(plain, k.ValueEncryptionKey, iv)).ToArray();
            var valueMac = ChatUtils.GenerateMac(SyncdMutation.Types.SyncdOperation.Set, enc, KeyId, k.ValueMacKey);
            var indexMac = CryptoUtils.HmacSign(indexForMac, k.IndexKey);
            var mutation = new SyncdMutation
            {
                Operation = SyncdMutation.Types.SyncdOperation.Set,
                Record = new SyncdRecord
                {
                    Index = new SyncdIndex { Blob = ByteString.CopyFrom(indexMac) },
                    Value = new SyncdValue { Blob = ByteString.CopyFrom(enc.Concat(valueMac).ToArray()) },
                    KeyId = new KeyId { Id = ByteString.CopyFrom(KeyId) },
                },
            };
            return (mutation, valueMac, indexMac);
        }

        [Test]
        public async Task DecodePatches_RecordThatDecryptsButFailsToDecode_IsSkippedButStaysInTheLtHash()
        {
            var keys = await KeysWithKey();
            var k = ChatUtils.MutationKeys(KeyData);

            var garbage = Record([9, 9, 9], [0x0A, 0x05, 0x01]); // field 1, declared length 5, one byte: truncated protobuf
            var indexJson = System.Text.Encoding.UTF8.GetBytes(ChatUtils.SerializeIndex(["mute", "x@s.whatsapp.net"]));
            var valid = Record(indexJson, new SyncActionData
            {
                Index = ByteString.CopyFrom(indexJson),
                Value = Mute().SyncAction,
                Version = 2,
            }.ToByteArray());

            var generator = new HashGenerator(new LTHashState());
            generator.Mix(garbage.mutation.Record.Index.Blob, garbage.valueMac, SyncdMutation.Types.SyncdOperation.Set);
            generator.Mix(valid.mutation.Record.Index.Blob, valid.valueMac, SyncdMutation.Types.SyncdOperation.Set);
            var expected = generator.Finish();
            var snapshotMac = ChatUtils.GenerateSnapshotMac(expected.Hash, 1, "regular", k.SnapshotMacKey);

            var patch = new SyncdPatch
            {
                Version = new SyncdVersion { Version = 1 },
                KeyId = new KeyId { Id = ByteString.CopyFrom(KeyId) },
                SnapshotMac = ByteString.CopyFrom(snapshotMac),
                PatchMac = ByteString.CopyFrom(ChatUtils.GeneratePatchMac(snapshotMac, [garbage.valueMac, valid.valueMac], 1, "regular", k.PatchMacKey)),
            };
            patch.Mutations.Add(garbage.mutation);
            patch.Mutations.Add(valid.mutation);

            // the server's LTHash includes the undecodable record: with it skipped the snapshot MAC check would throw
            var (state, mutations) = await ChatUtils.DecodePatches("regular", [patch], new LTHashState(), keys, 0, Log, true);

            Assert.That(state.Hash, Is.EqualTo(expected.Hash));
            Assert.That(state.IndexValueMap.Keys, Is.EquivalentTo(expected.IndexValueMap.Keys));
            Assert.That(Count(mutations), Is.EqualTo(1), "only the decodable record yields a mutation, and processing continued after the bad one");
            Assert.That(mutations[mutations.First()].SyncAction.Value.MuteAction.Muted, Is.True);
        }

        [Test]
        public async Task EncodeSyncdPatch_RoundTripsThroughDecodePatches_WithMacValidation()
        {
            var keys = await KeysWithKey();
            var (patch, state) = await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), keys);
            Assert.That(state.Version, Is.EqualTo(1));
            patch.Version = new SyncdVersion { Version = 1 };

            var (decoded, mutations) = await ChatUtils.DecodePatches(WAPatchName.RegularHigh, [patch], new LTHashState(), keys, 0, Log, true);

            Assert.That(decoded.Version, Is.EqualTo(1));
            Assert.That(decoded.Hash, Is.EqualTo(state.Hash));
            Assert.That(Count(mutations), Is.EqualTo(1));
            Assert.That(mutations[mutations.First()].Index, Is.EqualTo(new[] { "mute", "27123456789@s.whatsapp.net" }));
        }

        [Test]
        public async Task EncodeSyncdPatch_WithoutTheKey_ThrowsMissingKey()
        {
            var ex = Assert.ThrowsAsync<Boom>(async () => await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), new InMemorySignalKeyStore()));
            Assert.That(ex!.IsMissingKey, Is.True);
            await Task.CompletedTask;
        }

        // ------------------------------------------------------------------------------------ item 3 / 5: syncer

        private static BinaryNode Reply(string name, string version, bool hasMore = false, params SyncdPatch[] patches)
        {
            var collection = new BinaryNode("collection");
            collection.attrs["name"] = name;
            collection.attrs["version"] = version;
            collection.attrs["has_more_patches"] = hasMore ? "true" : "false";
            if (patches.Length > 0)
            {
                collection.content = new BinaryNode[] { new BinaryNode("patches", patches.Select(p => new BinaryNode("patch", p.ToByteArray())).ToArray()) };
            }
            var iq = new BinaryNode("iq", new BinaryNode("sync", collection));
            iq.attrs["type"] = "result";
            return iq;
        }

        private static BinaryNode Collection(BinaryNode query) => ((BinaryNode[])((BinaryNode[])query.content!)[0].content!)[0];

        private sealed class Rig
        {
            public InMemorySignalKeyStore Keys = null!;
            public readonly List<BinaryNode> Queries = [];
            public readonly List<ChatMutation> Emitted = [];
            public readonly BlockedCollections Blocked = new();
            public bool IsOpen = true;
            public Func<BinaryNode, int, Task<BinaryNode>> Handler = (_, _) => Task.FromResult(new BinaryNode("iq"));
            public AppStateSyncer Syncer = null!;
            public HttpClient? Http;

            public static async Task<Rig> Create(bool withKey = true)
            {
                var rig = new Rig { Keys = withKey ? await KeysWithKey() : new InMemorySignalKeyStore() };
                rig.Syncer = new AppStateSyncer(rig.Keys, node =>
                {
                    int n;
                    lock (rig.Queries) { rig.Queries.Add(node); n = rig.Queries.Count; }
                    return rig.Handler(node, n);
                }, Log, Verify, () => rig.IsOpen, () => "media.test", rig.Blocked, rig.Http);
                return rig;
            }

            public Task<LTHashState?> Sync(string name = "regular") => Syncer.SyncCollectionAsync(name, Syncer.Connection, m => Emitted.Add(m));
            public Task Resync(params string[] names) => Syncer.ResyncAsync(names, m => Emitted.Add(m));
            public async Task<LTHashState?> Saved(string name = "regular") => await Keys.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, name);
        }

        private static SyncdPatch BadMacPatch(ulong version) => new()
        {
            Version = new SyncdVersion { Version = version },
            KeyId = new KeyId { Id = ByteString.CopyFrom(KeyId) },
            SnapshotMac = ByteString.CopyFrom(new byte[32]),
            PatchMac = ByteString.CopyFrom(new byte[32]),
        };

        [Test]
        public async Task Sync_FreshCollection_RequestsSnapshot_AppliesPatch_SavesState_ClearsBlocked_AndEmitsMutations()
        {
            var rig = await Rig.Create();
            rig.Blocked.Add("regular_high");
            var (patch, state) = await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), rig.Keys);
            rig.Handler = (_, _) => Task.FromResult(Reply("regular_high", "0", false, patch));

            var result = await rig.Sync("regular_high");

            var attrs = Collection(rig.Queries.Single()).attrs;
            Assert.That(attrs["version"], Is.EqualTo("0"));
            Assert.That(attrs["return_snapshot"], Is.EqualTo("true"));
            Assert.That(result!.Version, Is.EqualTo(1));
            Assert.That((await rig.Saved("regular_high"))!.Hash, Is.EqualTo(state.Hash));
            Assert.That(rig.Blocked.Count, Is.EqualTo(0), "blockedCollections cleared on success");
            Assert.That(rig.Emitted, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Sync_ExistingState_SendsTheVersionAsStringAndNoSnapshot_ThenSnapshotOnEveryRetry()
        {
            var rig = await Rig.Create();
            await rig.Keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular", new LTHashState { Version = 5 });
            rig.Handler = (_, _) => Task.FromResult(Reply("regular", "5", false, BadMacPatch(6)));

            var result = await rig.Sync();

            Assert.That(result, Is.Null, "gave up after the second failed attempt");
            Assert.That(rig.Queries, Has.Count.EqualTo(2));
            var first = Collection(rig.Queries[0]).attrs;
            var second = Collection(rig.Queries[1]).attrs;
            Assert.That(first["version"], Is.EqualTo("5"));
            Assert.That(first["return_snapshot"], Is.EqualTo("false"));
            Assert.That(second["version"], Is.EqualTo("5"));
            Assert.That(second["return_snapshot"], Is.EqualTo("true"));
            Assert.That(rig.Blocked.Count, Is.EqualTo(0));
            Assert.That((await rig.Saved())!.Version, Is.EqualTo(5), "a failed page is not committed");
        }

        [Test]
        public async Task Sync_MissingKey_ParksTheCollectionAsBlocked()
        {
            var rig = await Rig.Create(withKey: false);
            rig.Handler = (_, _) => Task.FromResult(Reply("regular", "0", false, BadMacPatch(1)));

            Assert.That(await rig.Sync(), Is.Null);

            Assert.That(rig.Queries, Has.Count.EqualTo(2));
            Assert.That(rig.Blocked.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Sync_PaginationThatMakesNoProgress_FailsInsteadOfLooping()
        {
            var rig = await Rig.Create();
            await rig.Keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular", new LTHashState { Version = 5 });
            rig.Handler = (_, n) =>
            {
                if (n > 5) rig.Syncer.InvalidateConnection(); // safety net: without the guard this would spin forever
                return Task.FromResult(Reply("regular", "5", hasMore: true));
            };

            var result = await rig.Sync();

            Assert.That(result, Is.Null);
            Assert.That(rig.Queries, Has.Count.EqualTo(2), "each no-progress page counts as a failed attempt; the second one gives up");
        }

        [Test]
        public async Task Sync_ReplyWithoutTheCollection_FailsTheAttempt()
        {
            var rig = await Rig.Create();
            rig.Handler = (_, _) => Task.FromResult(Reply("other", "0"));
            Assert.That(await rig.Sync(), Is.Null);
            Assert.That(rig.Queries, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Sync_CollectionErrorReply_IsAFailedAttempt()
        {
            var rig = await Rig.Create();
            rig.Handler = (_, _) =>
            {
                var reply = Reply("regular", "0");
                Collection(reply).attrs["type"] = "error";
                return Task.FromResult(reply);
            };
            Assert.That(await rig.Sync(), Is.Null);
            Assert.That(rig.Queries, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Sync_ReconnectDuringAPage_DiscardsThatPage()
        {
            var rig = await Rig.Create();
            var (patch, _) = await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), rig.Keys);
            rig.Handler = (_, _) =>
            {
                rig.Syncer.InvalidateConnection(); // the connection ended while the page was in flight
                return Task.FromResult(Reply("regular", "0", false, patch));
            };

            Assert.That(await rig.Sync(), Is.Null);

            Assert.That(rig.Queries, Has.Count.EqualTo(1));
            Assert.That(await rig.Saved(), Is.Null, "the unfinished page was not committed");
            Assert.That(rig.Emitted, Is.Empty);
        }

        [Test]
        public async Task Sync_ReconnectAfterAFinishedPage_KeepsThatPage_AndStops()
        {
            var rig = await Rig.Create();
            var (patch, _) = await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), rig.Keys);
            rig.Handler = (_, n) =>
            {
                if (n == 2) { rig.Syncer.InvalidateConnection(); return Task.FromResult(Reply("regular_high", "1", false)); }
                return Task.FromResult(Reply("regular_high", "0", hasMore: true, patch));
            };

            Assert.That(await rig.Sync("regular_high"), Is.Null);

            Assert.That(rig.Queries, Has.Count.EqualTo(2));
            Assert.That((await rig.Saved("regular_high"))!.Version, Is.EqualTo(1), "the committed page stays committed");
            Assert.That(rig.Emitted, Has.Count.EqualTo(1), "and its mutations are still delivered");
        }

        [Test]
        public async Task Resync_ClosedConnection_SendsNothing()
        {
            var rig = await Rig.Create();
            rig.IsOpen = false;
            await rig.Resync("regular", "regular_low");
            Assert.That(rig.Queries, Is.Empty);
        }

        [Test]
        public async Task Resync_InvalidatedMidway_SkipsTheRemainingCollections()
        {
            var rig = await Rig.Create();
            rig.Handler = (q, _) =>
            {
                rig.Syncer.InvalidateConnection();
                return Task.FromResult(Reply(Collection(q).attrs["name"], "0"));
            };
            await rig.Resync("regular", "regular_low");
            Assert.That(rig.Queries, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Resync_SameCollectionIsSerialized_DifferentCollectionsRunConcurrently()
        {
            var rig = await Rig.Create();
            var gate = new TaskCompletionSource();
            rig.Handler = async (q, _) =>
            {
                if (Collection(q).attrs["name"] == "regular") await gate.Task;
                return Reply(Collection(q).attrs["name"], "0");
            };

            var a = rig.Resync("regular");
            var b = rig.Resync("regular");
            var other = rig.Resync("regular_low");

            await other.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            Assert.That(rig.Queries.Count(q => Collection(q).attrs["name"] == "regular"), Is.EqualTo(1), "the second sync of the same collection waits for the lock");

            gate.SetResult();
            await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(rig.Queries.Count(q => Collection(q).attrs["name"] == "regular"), Is.EqualTo(2));
        }

        // ------------------------------------------------------------------------------------ item 5: appPatch

        [Test]
        public async Task Patch_SyncsFirst_PostsAtTheSyncedVersion_SavesState_AndEmitsTheRoundTrippedMutation()
        {
            var rig = await Rig.Create();
            await rig.Keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, WAPatchName.RegularHigh, new LTHashState { Version = 7 });
            rig.Handler = (q, _) => Task.FromResult(Reply(Collection(q).attrs["name"], "7"));

            await rig.Syncer.PatchAsync(Mute(), KeyIdB64, true, m => rig.Emitted.Add(m));

            Assert.That(rig.Queries, Has.Count.EqualTo(2));
            Assert.That(Collection(rig.Queries[0]).content, Is.Null, "first query is the sync of the collection");
            var post = Collection(rig.Queries[1]);
            Assert.That(post.attrs["version"], Is.EqualTo("7"));
            Assert.That(post.attrs["return_snapshot"], Is.EqualTo("false"));
            var patch = SyncdPatch.Parser.ParseFrom((byte[])((BinaryNode[])post.content!)[0].content!);
            Assert.That(patch.Mutations, Has.Count.EqualTo(1));
            Assert.That((await rig.Saved(WAPatchName.RegularHigh))!.Version, Is.EqualTo(8));

            Assert.That(rig.Emitted, Has.Count.EqualTo(1));
            Assert.That(rig.Emitted[0].Index, Is.EqualTo(new[] { "mute", "27123456789@s.whatsapp.net" }));
            Assert.That(rig.Emitted[0].SyncAction.Value.MuteAction.Muted, Is.True);
            Assert.That(rig.Emitted[0].SyncAction.Version, Is.EqualTo(2));
        }

        [Test]
        public async Task Patch_WithoutEmitOwnEvents_DoesNotEmit()
        {
            var rig = await Rig.Create();
            rig.Handler = (q, _) => Task.FromResult(Reply(Collection(q).attrs["name"], "0"));
            await rig.Syncer.PatchAsync(Mute(), KeyIdB64, false, m => rig.Emitted.Add(m));
            Assert.That(rig.Emitted, Is.Empty);
            Assert.That((await rig.Saved(WAPatchName.RegularHigh))!.Version, Is.EqualTo(1));
        }

        [Test]
        public async Task Patch_WithoutAnAppStateKeyId_Fails400()
        {
            var rig = await Rig.Create();
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Syncer.PatchAsync(Mute(), null, true, _ => { }));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(400));
            Assert.That(rig.Queries, Is.Empty);
        }

        [Test]
        public async Task Patch_CollectionThatCannotBeSynced_Fails409_AndPostsNothing()
        {
            var rig = await Rig.Create();
            rig.Handler = (_, _) => throw new Boom("nope");
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Syncer.PatchAsync(Mute(), KeyIdB64, true, _ => { }));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(409));
            Assert.That(rig.Queries.All(q => Collection(q).content == null), Is.True);
        }

        [Test]
        public async Task Patch_ConnectionEndingDuringTheSync_Fails428()
        {
            var rig = await Rig.Create();
            rig.Handler = (q, _) =>
            {
                rig.Syncer.InvalidateConnection();
                return Task.FromResult(Reply(Collection(q).attrs["name"], "0"));
            };
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Syncer.PatchAsync(Mute(), KeyIdB64, true, _ => { }));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(428));
            Assert.That(rig.Queries, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Patch_ConcurrentPatchesOnTheSameCollection_ChainTheirVersions()
        {
            var rig = await Rig.Create();
            var version = 0;
            rig.Handler = (q, _) =>
            {
                // behaves like the server: the collection version is the one of the last posted patch
                var c = Collection(q);
                if (c.content != null) version = int.Parse(c.attrs["version"]) + 1;
                return Task.FromResult(Reply(c.attrs["name"], version.ToString()));
            };

            await Task.WhenAll(
                rig.Syncer.PatchAsync(Mute("1@s.whatsapp.net"), KeyIdB64, true, m => rig.Emitted.Add(m)),
                rig.Syncer.PatchAsync(Mute("2@s.whatsapp.net"), KeyIdB64, true, m => rig.Emitted.Add(m)));

            var posts = rig.Queries.Select(Collection).Where(c => c.content != null).Select(c => c.attrs["version"]).ToArray();
            Assert.That(posts, Is.EqualTo(new[] { "0", "1" }));
            Assert.That((await rig.Saved(WAPatchName.RegularHigh))!.Version, Is.EqualTo(2));
        }

        [Test]
        public void RoundTrip_KeepsIndexAndValue()
        {
            var m = AppStateSyncer.RoundTrip(Mute("a@g.us", false));
            Assert.That(m.Index, Is.EqualTo(new[] { "mute", "a@g.us" }));
            Assert.That(System.Text.Encoding.UTF8.GetString(m.SyncAction.Index.ToByteArray()), Is.EqualTo("[\"mute\",\"a@g.us\"]"));
            Assert.That(m.SyncAction.Value.MuteAction.HasMuted, Is.True);
            Assert.That(m.SyncAction.Value.MuteAction.Muted, Is.False);
        }

        // ------------------------------------------------------------------------------------ item 4: media host

        private sealed class RecordingHandler(Func<HttpRequestMessage, byte[]> respond) : HttpMessageHandler
        {
            public readonly List<Uri> Requests = [];
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(respond(request)) });
            }
        }

        private static byte[] EncryptBlob(byte[] plain, string type, byte[] mediaKey)
        {
            var keys = MediaMessageUtil.GetMediaKeys(mediaKey, type);
            using var aes = Aes.Create();
            aes.Key = keys.CipherKey;
            var cipher = aes.EncryptCbc(plain, keys.IV, PaddingMode.PKCS7);
            var mac = HMACSHA256.HashData(keys.MacKey, keys.IV.Concat(cipher).ToArray()).AsSpan(0, 10).ToArray();
            return cipher.Concat(mac).ToArray();
        }

        private static (ExternalBlobReference reference, byte[] file) Blob(byte[] plain, string type = "md-app-state")
        {
            var mediaKey = RandomNumberGenerator.GetBytes(32);
            var file = EncryptBlob(plain, type, mediaKey);
            return (new ExternalBlobReference { DirectPath = "/v/t62.1/abc", MediaKey = ByteString.CopyFrom(mediaKey), FileEncSha256 = ByteString.CopyFrom(SHA256.HashData(file)) }, file);
        }

        private static BinaryNode SnapshotReply(ExternalBlobReference reference)
        {
            var collection = new BinaryNode("collection", new BinaryNode("snapshot", reference.ToByteArray()));
            collection.attrs["name"] = "regular";
            collection.attrs["version"] = "3";
            return new BinaryNode("iq", new BinaryNode("sync", collection));
        }

        [TestCase("cdn-7.whatsapp.net", "cdn-7.whatsapp.net")]
        [TestCase(null, "mmg.whatsapp.net")]
        public async Task ExternalSnapshot_IsDownloadedFromTheMediaHost_OrTheDefault(string? host, string expectedHost)
        {
            var snapshot = new SyncdSnapshot { Version = new SyncdVersion { Version = 3 } };
            var (reference, file) = Blob(snapshot.ToByteArray());
            var handler = new RecordingHandler(_ => file);

            var result = await ChatUtils.ExtractSyncedPatches(SnapshotReply(reference), host, new HttpClient(handler));

            Assert.That(handler.Requests.Single().Host, Is.EqualTo(expectedHost));
            Assert.That(handler.Requests.Single().AbsolutePath, Is.EqualTo("/v/t62.1/abc"));
            Assert.That(result["regular"].Snapshot.Version.Version, Is.EqualTo(3));
        }

        [Test]
        public async Task ExternalPatch_IsDownloadedFromTheMediaHost()
        {
            var keys = await KeysWithKey();
            var (patch, _) = await ChatUtils.EncodeSyncdPatch(Mute(), KeyIdB64, new LTHashState(), keys);
            var mutations = new SyncdMutations();
            mutations.Mutations.AddRange(patch.Mutations);
            var (reference, file) = Blob(mutations.ToByteArray());
            patch.Mutations.Clear();
            patch.ExternalMutations = reference;
            patch.Version = new SyncdVersion { Version = 1 };
            var handler = new RecordingHandler(_ => file);

            var (state, map) = await ChatUtils.DecodePatches(WAPatchName.RegularHigh, [patch], new LTHashState(), keys, 0, Log, true, "cdn-9.whatsapp.net", new HttpClient(handler));

            Assert.That(handler.Requests.Single().Host, Is.EqualTo("cdn-9.whatsapp.net"));
            Assert.That(state.Version, Is.EqualTo(1));
            Assert.That(Count(map), Is.EqualTo(1));
        }

        [Test]
        public async Task SyncerUsesTheSocketMediaHostForExternalBlobs()
        {
            var snapshot = new SyncdSnapshot { Version = new SyncdVersion { Version = 3 } };
            var (reference, file) = Blob(snapshot.ToByteArray());
            var handler = new RecordingHandler(_ => file);
            var rig = new Rig { Keys = await KeysWithKey(), Http = new HttpClient(handler) };
            rig.Syncer = new AppStateSyncer(rig.Keys, _ => Task.FromResult(SnapshotReply(reference)), Log, new AppStateMacVerification(), () => true, () => "media.test", rig.Blocked, rig.Http);

            await rig.Sync();

            Assert.That(handler.Requests, Is.Not.Empty);
            Assert.That(handler.Requests.All(r => r.Host == "media.test"), Is.True);
        }

        [Test]
        public async Task HistoryNotification_IsDownloadedFromTheMediaHost()
        {
            var history = new HistorySync { SyncType = HistorySync.Types.HistorySyncType.Recent };
            using var compressed = new MemoryStream();
            using (var z = new ZLibStream(compressed, CompressionMode.Compress, true)) z.Write(history.ToByteArray());
            var (reference, file) = Blob(compressed.ToArray(), "md-msg-hist");
            var notification = new Message.Types.HistorySyncNotification
            {
                DirectPath = reference.DirectPath,
                MediaKey = reference.MediaKey,
                FileEncSha256 = reference.FileEncSha256,
                SyncType = Message.Types.HistorySyncType.Recent,
            };
            var handler = new RecordingHandler(_ => file);

            var result = await HistoryUtil.DownloadAndProcessHistorySyncNotification(notification, Log, "cdn-3.whatsapp.net", new HttpClient(handler));

            Assert.That(handler.Requests.Single().Host, Is.EqualTo("cdn-3.whatsapp.net"));
            Assert.That(result.SyncType, Is.EqualTo(HistorySync.Types.HistorySyncType.Recent));
        }

        [Test]
        public void MediaDownloadOptions_HostDefaultsToNull_AndTheDefaultMediaHostConstantIsMmg()
        {
            Assert.That(new MediaDownloadOptions().Host, Is.Null);
            Assert.That(MediaMessageUtil.DefaultMediaHost, Is.EqualTo("mmg.whatsapp.net"));
        }
    }
}
