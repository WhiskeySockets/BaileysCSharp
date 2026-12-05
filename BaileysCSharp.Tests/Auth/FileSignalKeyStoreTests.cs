using System.Text;
using System.Text.Json.Nodes;
using BaileysCSharp.Core.Auth;
using Proto;

namespace BaileysCSharp.Tests.Auth
{
    public class FileSignalKeyStoreTests
    {
        private static string Names(string dir) => string.Join(",", Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x));

        [Test]
        public void FixFileName_FollowsBaileys()
        {
            Assert.That(FileNameCodec.FixFileName("a/b:c::d"), Is.EqualTo("a__b-c--d"));
        }

        [TestCase("session", "27665245067.0", "session-27665245067.0.json")]
        [TestCase("sender-key", "1203630@g.us::27665245067.0::0", "sender-key-1203630@g.us--27665245067.0--0.json")]
        [TestCase("app-state-sync-key", "AAAAAKx/abc", "app-state-sync-key-AAAAAKx__abc.json")]
        [TestCase("tctoken", "1234@lid", "tctoken-1234@lid.json")]
        public void KeyFileName_Examples(string type, string id, string expected)
        {
            var t = SignalKeyTypes.All.Single(x => x.Name == type);
            Assert.That(FileNameCodec.KeyFileName(t, id), Is.EqualTo(expected));
        }

        [Test]
        public void KeyFileName_EscapesWindowsInvalidChars()
        {
            Assert.That(FileNameCodec.KeyFileName(SignalKeyTypes.LidMapping, "a\\b<c>?*|\"\n"),
                Is.EqualTo("lid-mapping-a%5Cb%3Cc%3E%3F%2A%7C%22%0A.json"));
        }

        [Test]
        public async Task HostileIds_StayInsideFolder()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            foreach (var id in new[] { "../../evil", "..\\..\\evil", "/etc/passwd", "C:\\evil", "..", "a/../../b" })
            {
                await store.SetOneAsync(SignalKeyTypes.LidMapping, id, "x");
                Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, id), Is.EqualTo("x"), id);
            }
            var parent = Directory.GetParent(fx.Root)!.FullName;
            Assert.That(File.Exists(Path.Combine(parent, "evil")), Is.False);
            Assert.That(Directory.GetDirectories(fx.Root), Is.Empty);
            Assert.That(Directory.GetFiles(fx.Root), Has.All.Matches<string>(f => Path.GetDirectoryName(f) == fx.Root));
        }

        [Test]
        public void SafeCombine_RejectsEscapes()
        {
            using var fx = TestFixtures.Empty();
            Assert.Throws<InvalidOperationException>(() => FileNameCodec.SafeCombine(fx.Root, Path.Combine("..", "x.json")));
            Assert.Throws<InvalidOperationException>(() => FileNameCodec.SafeCombine(fx.Root, Path.Combine("sub", "x.json")));
            Assert.That(FileNameCodec.SafeCombine(fx.Root, "ok.json"), Is.EqualTo(Path.Combine(Path.GetFullPath(fx.Root), "ok.json")));
        }

        [Test]
        public async Task SetNull_DeletesFile_AndSurvivesRestart()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            await store.SetOneAsync(SignalKeyTypes.PreKey, "5", Keys.Pair(1));
            Assert.That(Names(fx.Root), Is.EqualTo("pre-key-5.json"));
            await store.SetOneAsync(SignalKeyTypes.PreKey, "5", null);
            Assert.That(Names(fx.Root), Is.Empty);
            Assert.That(await new FileSignalKeyStore(fx.Root).GetOneAsync(SignalKeyTypes.PreKey, "5"), Is.Null);
        }

        [Test]
        public async Task Write_IsCompactBufferJson_AndLeavesNoTempFiles()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            await store.SetOneAsync(SignalKeyTypes.PreKey, "5", new BaileysCSharp.Core.Signal.LibSignal.KeyPair { Private = [1], Public = [2] });
            var text = await File.ReadAllTextAsync(Path.Combine(fx.Root, "pre-key-5.json"));
            Assert.That(text, Is.EqualTo("{\"private\":{\"type\":\"Buffer\",\"data\":\"AQ==\"},\"public\":{\"type\":\"Buffer\",\"data\":\"Ag==\"}}"));
            Assert.That(Directory.GetFiles(fx.Root, "*.tmp"), Is.Empty);
        }

        [Test]
        public async Task Overwrite_ReplacesAtomically_WithoutTempLeftovers()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            for (var i = 0; i < 20; i++) await store.SetOneAsync(SignalKeyTypes.LidMapping, "1", $"v{i}");
            Assert.That(Names(fx.Root), Is.EqualTo("lid-mapping-1.json"));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(fx.Root, "lid-mapping-1.json")), Is.EqualTo("\"v19\""));
        }

        [Test]
        public async Task ParallelWritesToSameFile_AreSerialisedAndLeaveValidJson()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => store.SetOneAsync(SignalKeyTypes.LidMapping, "1", $"value-{i}").AsTask())));
            var final = await store.GetOneAsync(SignalKeyTypes.LidMapping, "1");
            Assert.That(final, Does.StartWith("value-"));
            Assert.That(Directory.GetFiles(fx.Root, "*.tmp"), Is.Empty);
        }

        [Test]
        public async Task CorruptFile_IsAbsent_LoggedAndOptionallyQuarantined()
        {
            using var fx = TestFixtures.Empty();
            var log = new RecordingLogger();
            await File.WriteAllTextAsync(Path.Combine(fx.Root, "lid-mapping-1.json"), "{not json");
            var plain = new FileSignalKeyStore(fx.Root, log);
            Assert.That(await plain.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(log.Errors, Has.Count.EqualTo(1));
            Assert.That(File.Exists(Path.Combine(fx.Root, "lid-mapping-1.json")), Is.True);

            var quarantining = new FileSignalKeyStore(fx.Root, log, new FileSignalKeyStoreOptions { QuarantineCorruptFiles = true });
            Assert.That(await quarantining.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(File.Exists(Path.Combine(fx.Root, "lid-mapping-1.json.corrupt")), Is.True);
            Assert.That(File.Exists(Path.Combine(fx.Root, "lid-mapping-1.json")), Is.False);
        }

        [Test]
        public async Task Clear_KeepsCredsAndUnrelatedFiles()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            await File.WriteAllTextAsync(Path.Combine(fx.Root, "creds.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(fx.Root, "other.json"), "{}");
            await store.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "1", "a").Set(SignalKeyTypes.SenderKeyMemory, "g", new BaileysCSharp.Core.Signal.Group.SenderKeyMemory()));
            await store.ClearAsync();
            Assert.That(Names(fx.Root), Is.EqualTo("creds.json,other.json"));
        }

        // ---------- Baileys interop fixture ----------

        private static readonly (SignalKeyType Type, string Id, string File)[] Interop =
        [
            (SignalKeyTypes.PreKey, "12", "pre-key-12.json"),
            (SignalKeyTypes.Session, "27665245067.0", "session-27665245067.0.json"),
            (SignalKeyTypes.SenderKey, "1203630@g.us::27665245067.0::0", "sender-key-1203630@g.us--27665245067.0--0.json"),
            (SignalKeyTypes.SenderKeyMemory, "1203630@g.us", "sender-key-memory-1203630@g.us.json"),
            (SignalKeyTypes.AppStateSyncKey, "AAAAAKx/abc", "app-state-sync-key-AAAAAKx__abc.json"),
            (SignalKeyTypes.AppStateSyncVersion, "regular_high", "app-state-sync-version-regular_high.json"),
            (SignalKeyTypes.LidMapping, "27665245067", "lid-mapping-27665245067.json"),
            (SignalKeyTypes.LidMapping, "123456789012345_reverse", "lid-mapping-123456789012345_reverse.json"),
            (SignalKeyTypes.DeviceList, "27665245067", "device-list-27665245067.json"),
            (SignalKeyTypes.TcToken, "123456789012345@lid", "tctoken-123456789012345@lid.json"),
            (SignalKeyTypes.IdentityKey, "27665245067.0", "identity-key-27665245067.0.json"),
        ];

        [Test]
        public async Task BaileysFolder_EveryKeyType_ReadsAndRoundTripsWithSameContent()
        {
            using var source = TestFixtures.Copy(Path.Combine("Auth", "BaileysMultiFile"));
            using var target = TestFixtures.Empty();
            var reader = new FileSignalKeyStore(source.Root);
            var writer = new FileSignalKeyStore(target.Root);

            // every non-creds file in the fixture is covered by the table
            Assert.That(Interop.Select(x => x.File).OrderBy(x => x),
                Is.EqualTo(Directory.GetFiles(source.Root).Select(Path.GetFileName).Where(n => n != "creds.json").OrderBy(x => x)));

            var set = new SignalDataSet();
            foreach (var (type, id, file) in Interop)
            {
                Assert.That(FileNameCodec.KeyFileName(type, id), Is.EqualTo(file));
                var value = await ReadUntyped(reader, type, id);
                Assert.That(value, Is.Not.Null, $"{file} not read");
                set.SetObject(type, id, value);
            }
            await writer.SetAsync(set);

            foreach (var (_, _, file) in Interop)
            {
                var expected = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(source.Root, file)))!;
                var actual = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(target.Root, file)))!;
                Assert.That(JsonNode.DeepEquals(expected, actual), Is.True, $"{file} differs:\n{expected}\n{actual}");
            }
        }

        [Test]
        public async Task BaileysFolder_ValuesDecodeToExpectedContent()
        {
            using var source = TestFixtures.Copy(Path.Combine("Auth", "BaileysMultiFile"));
            var store = new FileSignalKeyStore(source.Root);

            var pre = (await store.GetOneAsync(SignalKeyTypes.PreKey, "12"))!;
            Assert.That(pre.Private, Has.Length.EqualTo(32));
            Assert.That(pre.Public, Has.Length.EqualTo(32));

            var session = (await store.GetOneAsync(SignalKeyTypes.Session, "27665245067.0"))!;
            Assert.That(session.Sessions, Has.Count.EqualTo(1));

            var senderKey = (await store.GetOneAsync(SignalKeyTypes.SenderKey, "1203630@g.us::27665245067.0::0"))!;
            Assert.That(Encoding.UTF8.GetString(senderKey), Does.StartWith("[{\"senderKeyId\":1234"));

            var mem = (await store.GetOneAsync(SignalKeyTypes.SenderKeyMemory, "1203630@g.us"))!;
            Assert.That(mem.Keys, Is.EquivalentTo(new[] { "27665245067.0", "27797798179.0" }));

            var app = (await store.GetOneAsync(SignalKeyTypes.AppStateSyncKey, "AAAAAKx/abc"))!;
            Assert.That(app.Timestamp, Is.EqualTo(1712123250547));
            Assert.That(app.Fingerprint.RawId, Is.EqualTo(1234u));
            Assert.That(app.Fingerprint.DeviceIndexes, Is.EqualTo(new uint[] { 0, 1 }));

            var ver = (await store.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular_high"))!;
            Assert.That(ver.Version, Is.EqualTo(7));
            Assert.That(ver.Hash, Has.Length.EqualTo(128));
            Assert.That(ver.IndexValueMap.Keys, Is.EqualTo(new[] { Convert.ToBase64String("idx1"u8.ToArray()) }));

            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "27665245067"), Is.EqualTo("123456789012345"));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "123456789012345_reverse"), Is.EqualTo("27665245067"));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.DeviceList, "27665245067"), Is.EqualTo(new[] { "0", "3" }));
            var tc = (await store.GetOneAsync(SignalKeyTypes.TcToken, "123456789012345@lid"))!;
            Assert.That((tc.Token.Length, tc.Timestamp, tc.SenderTimestamp), Is.EqualTo((20, "1712123250", (long?)1712123251)));
            Assert.That((await store.GetOneAsync(SignalKeyTypes.IdentityKey, "27665245067.0"))![0], Is.EqualTo(5));
        }

        [Test]
        public async Task AppStateSyncKey_ReadsProtobufJsLongTimestamp()
        {
            using var fx = TestFixtures.Empty();
            const long ts = 1712123250547;
            var low = unchecked((int)(ts & 0xFFFFFFFF)); var high = (int)(ts >> 32);
            await File.WriteAllTextAsync(Path.Combine(fx.Root, "app-state-sync-key-k1.json"),
                $"{{\"keyData\":{{\"0\":1,\"1\":2}},\"timestamp\":{{\"low\":{low},\"high\":{high},\"unsigned\":false}}}}");
            var store = new FileSignalKeyStore(fx.Root);
            var key = (await store.GetOneAsync(SignalKeyTypes.AppStateSyncKey, "k1"))!;
            Assert.That(key.Timestamp, Is.EqualTo(ts));
            Assert.That(key.KeyData.ToByteArray(), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(key.Fingerprint, Is.Null);
        }

        private static async Task<object?> ReadUntyped(FileSignalKeyStore store, SignalKeyType type, string id)
        {
            var method = typeof(SignalKeyStoreExtensions).GetMethod(nameof(SignalKeyStoreExtensions.GetOneAsync))!.MakeGenericMethod(type.ValueType);
            dynamic task = method.Invoke(null, [store, type, id, CancellationToken.None])!;
            return await task;
        }

        // ---------- MultiFileAuthState ----------

        [Test]
        public async Task MultiFileAuthState_NewFolder_CreatesFolderAndFreshCreds_SaveWritesCreds()
        {
            using var fx = TestFixtures.Empty();
            var folder = Path.Combine(fx.Root, "a", "b");
            await using var state = await MultiFileAuthState.OpenAsync(folder);
            Assert.That(Directory.Exists(folder));
            Assert.That(state.Creds.RegistrationId, Is.Not.Zero);
            await state.SaveCredsAsync();
            Assert.That(File.Exists(Path.Combine(folder, "creds.json")));

            await using var again = await MultiFileAuthState.OpenAsync(folder);
            Assert.That(again.Creds.RegistrationId, Is.EqualTo(state.Creds.RegistrationId));
            Assert.That(again.Creds.NoiseKey.Public, Is.EqualTo(state.Creds.NoiseKey.Public));
            Assert.That(Directory.GetFiles(folder, "*.tmp"), Is.Empty);
        }

        [Test]
        public void MultiFileAuthState_FileAtFolderPath_Throws()
        {
            using var fx = TestFixtures.Empty();
            var path = Path.Combine(fx.Root, "iamafile");
            File.WriteAllText(path, "x");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => MultiFileAuthState.OpenAsync(path));
            Assert.That(ex!.Message, Does.StartWith("found something that is not a directory at"));
        }

        [Test]
        public async Task MultiFileAuthState_OpensBaileysFolder_CredsAndKeys()
        {
            using var source = TestFixtures.Copy(Path.Combine("Auth", "BaileysMultiFile"));
            await using var state = await MultiFileAuthState.OpenAsync(source.Root);
            Assert.That(state.Creds.RegistrationId, Is.EqualTo(12345));
            Assert.That(state.Creds.SignedPreKey.KeyId, Is.EqualTo(1u));
            Assert.That(state.Creds.NoiseKey.Private, Has.Length.EqualTo(32));
            Assert.That(await state.Keys.GetOneAsync(SignalKeyTypes.PreKey, "12"), Is.Not.Null);
        }

        [Test]
        public async Task MultiFileAuthState_UnreadableCreds_StartsFresh()
        {
            using var fx = TestFixtures.Empty();
            await File.WriteAllTextAsync(Path.Combine(fx.Root, "creds.json"), "garbage{");
            var log = new RecordingLogger();
            await using var state = await MultiFileAuthState.OpenAsync(fx.Root, log);
            Assert.That(state.Creds.RegistrationId, Is.Not.Zero);
            Assert.That(log.Errors, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task MissingKey_ReturnsNull_WithoutThrowingFileNotFound()
        {
            using var fx = TestFixtures.Empty();
            var store = new FileSignalKeyStore(fx.Root);
            await store.SetOneAsync(SignalKeyTypes.LidMapping, "present", "1");

            // the exception would be caught inside the store, so watch first-chance exceptions that mention this private folder
            var seen = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                if (e.Exception is FileNotFoundException or DirectoryNotFoundException && e.Exception.Message.Contains(fx.Root, StringComparison.OrdinalIgnoreCase))
                    seen.Add(e.Exception);
            }

            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
            try
            {
                var result = await store.GetAsync(SignalKeyTypes.LidMapping, ["missing-1", "missing-2", "present"]);
                Assert.That(result.Keys, Is.EquivalentTo(new[] { "present" }));
                Assert.That(await store.GetOneAsync(SignalKeyTypes.Session, "27123.0"), Is.Null);
            }
            finally { AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance; }

            Assert.That(seen, Is.Empty);
        }
    }
}
