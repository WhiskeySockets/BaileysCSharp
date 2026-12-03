using BaileysCSharp.Core.Auth;
using System.Text;

namespace BaileysCSharp.Tests.Auth
{
    /// <summary>Legacy-layout migration. Legacy folders are built from copies of the shipped TestData fixtures only.</summary>
    public class LegacyLayoutMigratorTests
    {
        private const string LegacyVersionJson = "{\"version\":5,\"hash\":\"" + "AAAA" + "\",\"indexValueMap\":{\"bWFj\":\"dmFsdWU=\"}}";

        /// <summary>Legacy folder: creds + session/ + pre-key/ from fixtures, plus sender-key/ and app-state-sync-version/ files and a store.db.</summary>
        private static TestFixtures BuildLegacy()
        {
            var fx = TestFixtures.Copy("Signal/OneToOne");
            Directory.CreateDirectory(fx.PathTo("pre-key"));
            File.Copy(Path.Combine(TestFixtures.DataRoot, "Signal", "CreateSession", "pre-key", "7.json"), fx.PathTo("pre-key", "7.json"));
            Directory.CreateDirectory(fx.PathTo("sender-key"));
            File.WriteAllText(fx.PathTo("sender-key", "g@g.us__a.0.json"), "{\"SenderKeys\":[]}");
            Directory.CreateDirectory(fx.PathTo("sender-key-memory"));
            File.WriteAllText(fx.PathTo("sender-key-memory", "g@g.us.json"), "{}");
            Directory.CreateDirectory(fx.PathTo("app-state-sync-version"));
            File.WriteAllText(fx.PathTo("app-state-sync-version", "regular_high.json"), LegacyVersionJson);
            File.WriteAllText(fx.PathTo("store.db"), "not really a database");
            return fx;
        }

        private static string[] BackupsOf(TestFixtures fx)
            => Directory.GetDirectories(Path.GetDirectoryName(fx.Root)!, "data.bak-*");

        [Test]
        public void NeedsMigration_OnlyForLegacyFoldersWithoutMarker()
        {
            using var legacy = BuildLegacy();
            using var modern = TestFixtures.Copy("Auth/BaileysMultiFile");
            using var empty = TestFixtures.Empty();

            Assert.That(LegacyLayoutMigrator.NeedsMigration(legacy.Root), Is.True);
            Assert.That(LegacyLayoutMigrator.NeedsMigration(modern.Root), Is.False);
            Assert.That(LegacyLayoutMigrator.NeedsMigration(empty.Root), Is.False);
            Assert.That(LegacyLayoutMigrator.NeedsMigration(Path.Combine(empty.Root, "missing")), Is.False);
        }

        [Test]
        public void Migrate_ConvertsFilesBacksUpAndWritesMarker()
        {
            using var fx = BuildLegacy();

            var result = LegacyLayoutMigrator.Migrate(fx.Root);

            Assert.That(result.Migrated, Is.True);
            Assert.That(result.ConvertedFiles["session"], Is.EqualTo(2));
            Assert.That(result.ConvertedFiles["pre-key"], Is.EqualTo(1));
            Assert.That(result.ConvertedFiles["app-state-sync-version"], Is.EqualTo(1));
            Assert.That(result.DroppedSenderKeyFiles, Is.EqualTo(2));
            Assert.That(result.CredsRewritten, Is.True);

            Assert.That(File.Exists(fx.PathTo("session-27797798179.0.json")), Is.True);
            Assert.That(File.Exists(fx.PathTo("session-27665245067.0.json")), Is.True);
            Assert.That(File.Exists(fx.PathTo("pre-key-7.json")), Is.True);
            Assert.That(File.Exists(fx.PathTo("app-state-sync-version-regular_high.json")), Is.True);
            foreach (var dir in new[] { "session", "pre-key", "sender-key", "sender-key-memory", "app-state-sync-version" })
                Assert.That(Directory.Exists(fx.PathTo(dir)), Is.False, dir);
            Assert.That(File.ReadAllText(fx.PathTo(LegacyLayoutMigrator.MarkerFileName)), Is.EqualTo(LegacyLayoutMigrator.LayoutVersion));
            Assert.That(File.Exists(fx.PathTo("creds.json.bak")), Is.True, "previous creds kept");
            Assert.That(File.Exists(fx.PathTo("store.db")), Is.True, "unrelated files stay");

            // backup is a full copy of the legacy folder
            var backups = BackupsOf(fx);
            Assert.That(backups, Has.Length.EqualTo(1));
            Assert.That(result.BackupPath, Is.EqualTo(backups[0]));
            Assert.That(File.Exists(Path.Combine(backups[0], "session", "session-27797798179.0.json")), Is.True);
            Assert.That(File.Exists(Path.Combine(backups[0], "sender-key", "g@g.us__a.0.json")), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(backups[0], "store.db")), Is.EqualTo("not really a database"));
        }

        [Test]
        public async Task Migrate_ProducesKeysThatTheNewStoreReads()
        {
            using var fx = BuildLegacy();
            LegacyLayoutMigrator.Migrate(fx.Root);

            var store = new FileSignalKeyStore(fx.Root, options: new FileSignalKeyStoreOptions { MigrateLegacyLayout = false });
            Assert.That(await store.GetOneAsync(SignalKeyTypes.Session, "27797798179.0"), Is.Not.Null);
            Assert.That(await store.GetOneAsync(SignalKeyTypes.PreKey, "7"), Is.Not.Null);
            var version = await store.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular_high");
            Assert.That(version!.Version, Is.EqualTo(5));
            Assert.That(version.IndexValueMap["bWFj"].ValueMac, Is.EqualTo(Encoding.UTF8.GetBytes("value")));
        }

        [Test]
        public void Migrate_IsIdempotent()
        {
            using var fx = BuildLegacy();
            LegacyLayoutMigrator.Migrate(fx.Root);
            var before = Directory.GetFiles(fx.Root).OrderBy(x => x).Select(f => (f, File.ReadAllBytes(f))).ToList();

            var second = LegacyLayoutMigrator.Migrate(fx.Root);

            Assert.That(second.Migrated, Is.False);
            Assert.That(BackupsOf(fx), Has.Length.EqualTo(1), "no second backup");
            var after = Directory.GetFiles(fx.Root).OrderBy(x => x).Select(f => (f, File.ReadAllBytes(f))).ToList();
            Assert.That(after.Select(x => x.f), Is.EqualTo(before.Select(x => x.f)));
            for (var i = 0; i < before.Count; i++) Assert.That(after[i].Item2, Is.EqualTo(before[i].Item2), before[i].f);
        }

        [Test]
        public void Migrate_AcceptsTypePrefixedFilesInsideTheSubFolder()
        {
            using var fx = BuildLegacy(); // OneToOne fixture files are session/session-<id>.json
            var result = LegacyLayoutMigrator.Migrate(fx.Root);
            Assert.That(File.Exists(fx.PathTo("session-27665245067.0.json")), Is.True);
            Assert.That(File.Exists(fx.PathTo("session-session-27665245067.0.json")), Is.False);
            Assert.That(result.SkippedUnreadableFiles, Is.EqualTo(0));
        }

        [Test]
        public void Migrate_UnreadableFile_IsSkippedAndCounted()
        {
            using var fx = BuildLegacy();
            File.WriteAllText(fx.PathTo("session", "garbage.json"), "{ not json");

            var result = LegacyLayoutMigrator.Migrate(fx.Root);

            Assert.That(result.SkippedUnreadableFiles, Is.EqualTo(1));
            Assert.That(File.Exists(fx.PathTo("session-garbage.json")), Is.False);
            Assert.That(File.Exists(Path.Combine(result.BackupPath!, "session", "garbage.json")), Is.True, "kept in the backup");
        }

        [Test]
        public void Migrate_Failure_RestoresTheFolderFromTheBackup()
        {
            using var fx = BuildLegacy();
            // a directory where the converted file must go makes the atomic write fail part-way through
            Directory.CreateDirectory(fx.PathTo("session-27797798179.0.json"));
            var before = Snapshot(fx.Root);

            var ex = Assert.Throws<LegacyLayoutMigrationException>(() => LegacyLayoutMigrator.Migrate(fx.Root));

            Assert.That(ex!.Restored, Is.True);
            Assert.That(Snapshot(fx.Root), Is.EqualTo(before));
            Assert.That(File.Exists(fx.PathTo(LegacyLayoutMigrator.MarkerFileName)), Is.False);
            Assert.That(Directory.Exists(ex.BackupPath), Is.True, "backup is kept");
        }

        private static List<string> Snapshot(string root) =>
            Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(root, p) + (File.Exists(p) ? ":" + Convert.ToHexString(File.ReadAllBytes(p)) : "")).OrderBy(x => x).ToList();

        [Test]
        public async Task OpenAsync_MigratesAutomatically_AndCanBeDisabled()
        {
            using var auto = BuildLegacy();
            await using (var state = await MultiFileAuthState.OpenAsync(auto.Root))
            {
                Assert.That(File.Exists(auto.PathTo("session-27797798179.0.json")), Is.True);
                Assert.That(state.Creds.NoiseKey, Is.Not.Null);
            }

            using var off = BuildLegacy();
            await using (await MultiFileAuthState.OpenAsync(off.Root, options: new FileSignalKeyStoreOptions { MigrateLegacyLayout = false }))
            {
                Assert.That(Directory.Exists(off.PathTo("session")), Is.True);
                Assert.That(BackupsOf(off), Is.Empty);
            }
        }

        [Test]
        public async Task OpenAsync_NewLayoutFolder_IsNotTouched()
        {
            using var fx = TestFixtures.Copy("Auth/BaileysMultiFile");
            var before = Snapshot(fx.Root);
            await using (await MultiFileAuthState.OpenAsync(fx.Root)) { }
            Assert.That(Snapshot(fx.Root), Is.EqualTo(before));
            Assert.That(BackupsOf(fx), Is.Empty);
        }
    }
}
