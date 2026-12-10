using System.Text.Json;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// Byte equality of the outgoing app-state patch with upstream Baileys. TestData/apppatch-golden.json was produced by running upstream's
    /// <c>chatModificationToAppPatch</c> + <c>encodeSyncdPatch</c> (baileys-core wasm, protococktail) with a fixed key, IV and Date.now();
    /// the generator lives outside the repo. Each scenario checks the SyncActionData plaintext, the whole SyncdPatch, the new LTHash state and the full iq node.
    /// </summary>
    public class AppPatchGoldenTests
    {
        private static JsonElement Golden => JsonDocument.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "apppatch-golden.json"))).RootElement;

        private static byte[] B(JsonElement e) => Convert.FromBase64String(e.GetString()!);

        public static IEnumerable<string> ScenarioNames()
        {
            foreach (var s in Golden.GetProperty("scenarios").EnumerateArray())
                yield return s.GetProperty("name").GetString()!;
        }

        private static JsonElement Scenario(string name) => Golden.GetProperty("scenarios").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

        private static ChatModification Modification(string name, JsonElement fixedInputs)
        {
            var lm = fixedInputs.GetProperty("lastMessages")[0];
            var messages = new List<MinimalMessage>
            {
                new()
                {
                    Key = new MessageKey
                    {
                        RemoteJid = lm.GetProperty("key").GetProperty("remoteJid").GetString(),
                        Id = lm.GetProperty("key").GetProperty("id").GetString(),
                        FromMe = lm.GetProperty("key").GetProperty("fromMe").GetBoolean(),
                    },
                    MessageTimestamp = lm.GetProperty("messageTimestamp").GetInt64(),
                },
            };
            return name switch
            {
                "toggle_on" => new GroupHistoryToggleChatModification { GroupHistoryToggle = true },
                "toggle_off_after_toggle" => new GroupHistoryToggleChatModification { GroupHistoryToggle = false },
                "archive_empty" or "archive_after_toggle" => new ArchiveChatModification { Archive = true, LastMessages = messages },
                "mute_high" => new MuteChatModification { Mute = 1700003600000 },
                "unmute_high" => new MuteChatModification { Mute = null },
                _ => throw new NotSupportedException(name),
            };
        }

        private static LTHashState State(JsonElement s)
        {
            var state = new LTHashState { Version = s.GetProperty("version").GetInt64(), Hash = B(s.GetProperty("hash")) };
            foreach (var kv in s.GetProperty("indexValueMap").EnumerateObject())
                state.IndexValueMap[kv.Name] = new LTHashIndexValue { ValueMac = B(kv.Value) };
            return state;
        }

        private static void AssertState(LTHashState actual, JsonElement expected)
        {
            Assert.That(actual.Version, Is.EqualTo(expected.GetProperty("version").GetInt64()), "version");
            Assert.That(Convert.ToBase64String(actual.Hash), Is.EqualTo(expected.GetProperty("hash").GetString()), "lthash");
            var map = expected.GetProperty("indexValueMap").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
            Assert.That(actual.IndexValueMap.ToDictionary(p => p.Key, p => Convert.ToBase64String(p.Value.ValueMac)), Is.EquivalentTo(map), "indexValueMap");
        }

        private static async Task<InMemorySignalKeyStore> Keys(JsonElement fixedInputs)
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.AppStateSyncKey, fixedInputs.GetProperty("keyId").GetString()!,
                new Message.Types.AppStateSyncKeyData { KeyData = ByteString.CopyFrom(B(fixedInputs.GetProperty("keyData"))) });
            return keys;
        }

        private static WAPatchCreate Create(string name, JsonElement fixedInputs, JsonElement s)
            => ChatSocket.BuildAppPatch(Modification(name, fixedInputs), s.GetProperty("jid").GetString()!, fixedInputs.GetProperty("timestampMs").GetInt64());

        [TestCaseSource(nameof(ScenarioNames))]
        public async Task PatchIsByteIdenticalToUpstream(string name)
        {
            var fixedInputs = Golden.GetProperty("fixed");
            var s = Scenario(name);
            var create = Create(name, fixedInputs, s);

            Assert.That(create.Type, Is.EqualTo(s.GetProperty("collection").GetString()));
            Assert.That(create.ApiVersion, Is.EqualTo(s.GetProperty("apiVersion").GetInt64()));
            Assert.That(create.Index, Is.EqualTo(s.GetProperty("index").EnumerateArray().Select(e => e.GetString()).ToArray()));
            Assert.That(Convert.ToBase64String(create.SyncAction.ToByteArray()), Is.EqualTo(s.GetProperty("syncActionValue").GetString()), "SyncActionValue");

            var plain = new SyncActionData
            {
                Index = ByteString.CopyFrom(System.Text.Encoding.UTF8.GetBytes(ChatUtils.SerializeIndex(create.Index))),
                Value = create.SyncAction,
                Padding = ByteString.Empty,
                Version = (int)create.ApiVersion,
            };
            Assert.That(Convert.ToBase64String(plain.ToByteArray()), Is.EqualTo(s.GetProperty("syncActionData").GetString()), "SyncActionData");

            var keys = await Keys(fixedInputs);
            var (patch, newState) = await ChatUtils.EncodeSyncdPatch(create, fixedInputs.GetProperty("keyId").GetString()!, State(s.GetProperty("stateIn")), keys, B(fixedInputs.GetProperty("iv")));

            Assert.That(Convert.ToBase64String(patch.SnapshotMac.ToByteArray()), Is.EqualTo(s.GetProperty("snapshotMac").GetString()), "snapshotMac");
            Assert.That(Convert.ToBase64String(patch.PatchMac.ToByteArray()), Is.EqualTo(s.GetProperty("patchMac").GetString()), "patchMac");
            Assert.That(Convert.ToBase64String(patch.ToByteArray()), Is.EqualTo(s.GetProperty("patch").GetString()), "SyncdPatch bytes");
            AssertState(newState, s.GetProperty("stateOut"));
        }

        [TestCaseSource(nameof(ScenarioNames))]
        public async Task IqNodeIsByteIdenticalToUpstream(string name)
        {
            var fixedInputs = Golden.GetProperty("fixed");
            var s = Scenario(name);
            var create = Create(name, fixedInputs, s);
            var keys = await Keys(fixedInputs);
            var collection = create.Type;
            var stateIn = State(s.GetProperty("stateIn"));
            await keys.SetOneAsync(SignalKeyTypes.AppStateSyncVersion, collection, stateIn);

            var queries = new List<BinaryNode>();
            var syncer = new AppStateSyncer(keys, node =>
            {
                queries.Add(node);
                // the pre-patch sync is answered with an up-to-date, empty collection; the patch itself with an empty ack
                var sync = new BinaryNode("sync", new BinaryNode("collection") { attrs = new Dictionary<string, string> { { "name", collection }, { "version", stateIn.Version.ToString() } } });
                return Task.FromResult(new BinaryNode("iq") { attrs = new Dictionary<string, string> { { "type", "result" } }, content = new[] { sync } });
            }, new DefaultLogger { Level = LogLevel.Fatal }, new AppStateMacVerification { Patch = true, Snapshot = true }, () => true, () => "media.test", new BlockedCollections())
            {
                FixedIv = B(fixedInputs.GetProperty("iv")),
            };

            await syncer.PatchAsync(create, fixedInputs.GetProperty("keyId").GetString(), false, _ => { });

            Assert.That(queries, Has.Count.EqualTo(2), "one sync query, then the patch");
            var iq = queries[1];
            iq.attrs["id"] = fixedInputs.GetProperty("iqId").GetString()!; // BaseSocket.Query adds it last
            Assert.That(Convert.ToBase64String(BufferWriter.EncodeBinaryNode(iq).ToByteArray()), Is.EqualTo(s.GetProperty("iq").GetString()), "iq bytes");

            // and the state saved afterwards is the one the patch produced
            AssertState((await keys.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, collection))!, s.GetProperty("stateOut"));
        }

        [Test]
        public async Task SecondPatchCarriesTheStateOfTheFirst()
        {
            var fixedInputs = Golden.GetProperty("fixed");
            var first = Scenario("toggle_on");
            var second = Scenario("archive_after_toggle");
            var keys = await Keys(fixedInputs);
            var keyId = fixedInputs.GetProperty("keyId").GetString()!;
            var iv = B(fixedInputs.GetProperty("iv"));

            var (_, afterFirst) = await ChatUtils.EncodeSyncdPatch(Create("toggle_on", fixedInputs, first), keyId, new LTHashState(), keys, iv);
            Assert.That(afterFirst.Version, Is.EqualTo(1));

            // the state produced by C# (not the golden one) feeds the second patch
            var (patch, afterSecond) = await ChatUtils.EncodeSyncdPatch(Create("archive_after_toggle", fixedInputs, second), keyId, afterFirst, keys, iv);
            Assert.That(Convert.ToBase64String(patch.ToByteArray()), Is.EqualTo(second.GetProperty("patch").GetString()));
            AssertState(afterSecond, second.GetProperty("stateOut"));
            Assert.That(afterSecond.Version, Is.EqualTo(2));
        }
    }
}
