using System.Globalization;
using System.Text;
using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>Outcome of <see cref="LegacyLayoutMigrator.Migrate"/>.</summary>
    public sealed class LegacyMigrationResult
    {
        /// <summary>False when the folder was already migrated or is not in the legacy layout.</summary>
        public bool Migrated { get; init; }
        /// <summary>Sibling folder holding the copy taken before anything was changed, or null when nothing was done.</summary>
        public string? BackupPath { get; init; }
        /// <summary>Converted key files per key type name.</summary>
        public IReadOnlyDictionary<string, int> ConvertedFiles { get; init; } = new Dictionary<string, int>();
        /// <summary>Legacy sender-key / sender-key-memory files that were dropped (they are regenerated through distribution messages).</summary>
        public int DroppedSenderKeyFiles { get; init; }
        /// <summary>Legacy files that could not be read and were left out of the new layout.</summary>
        public int SkippedUnreadableFiles { get; init; }
        public bool CredsRewritten { get; init; }
    }

    public sealed class LegacyLayoutMigrationException : Exception
    {
        public string BackupPath { get; }
        public bool Restored { get; }

        public LegacyLayoutMigrationException(string message, string backupPath, bool restored, Exception inner)
            : base(message, inner)
        {
            BackupPath = backupPath;
            Restored = restored;
        }
    }

    /// <summary>
    /// Converts the folder layout older versions of this library used (<c>{folder}/{type}/{id}.json</c> sub-folders, pretty-printed JSON, flat
    /// <c>signedPreKey</c> in <c>creds.json</c>) into the Baileys <c>useMultiFileAuthState</c> layout (<c>{folder}/{type}-{id}.json</c>).
    /// <list type="number">
    /// <item>Copies the whole folder to the sibling <c>{folder}.bak-{yyyyMMddHHmmss}</c> (aborts, changing nothing, when that fails).</item>
    /// <item>Per key type (<c>pre-key, session, app-state-sync-key, app-state-sync-version</c>) reads every <c>*.json</c> of the sub-folder through
    /// the type's tolerant codec, writes <c>{type}-{id}.json</c> atomically in the Baileys form, deletes the old file and removes the empty sub-folder.</item>
    /// <item>Drops <c>sender-key</c> and <c>sender-key-memory</c> (not migrated, see doc 31 section 6.3).</item>
    /// <item>Rewrites <c>creds.json</c> in the Baileys shape (keeping the previous file as <c>creds.json.bak</c>).</item>
    /// <item>Writes the marker file <c>.baileyscsharp-layout</c> containing <c>2</c>.</item>
    /// </list>
    /// Any failure restores the folder from the backup and throws <see cref="LegacyLayoutMigrationException"/>. Running it again after a
    /// success does nothing.
    /// </summary>
    public static class LegacyLayoutMigrator
    {
        public const string MarkerFileName = ".baileyscsharp-layout";
        public const string LayoutVersion = "2";

        private static readonly string[] MigratedTypeFolders = ["pre-key", "session", "app-state-sync-key", "app-state-sync-version"];
        private static readonly string[] DroppedTypeFolders = ["sender-key", "sender-key-memory"];

        /// <summary>True when the folder has a legacy key sub-folder and no marker file.</summary>
        public static bool NeedsMigration(string folder)
        {
            if (!Directory.Exists(folder)) return false;
            if (File.Exists(Path.Combine(folder, MarkerFileName))) return false;
            return MigratedTypeFolders.Concat(DroppedTypeFolders).Any(name => Directory.Exists(Path.Combine(folder, name)));
        }

        public static LegacyMigrationResult Migrate(string folder, ILogger? logger = null)
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!NeedsMigration(folder)) return new LegacyMigrationResult { Migrated = false };

            var backup = CreateBackup(folder, logger);
            try
            {
                var result = MigrateCore(folder, backup, logger);
                logger?.Info($"Migrated '{folder}' to the Baileys auth layout (backup: '{backup}')");
                return result;
            }
            catch (Exception ex)
            {
                var restored = TryRestore(folder, backup, logger);
                throw new LegacyLayoutMigrationException(
                    $"Migrating '{folder}' failed and the folder was {(restored ? "restored from" : "NOT restored; restore it manually from")} the backup '{backup}': {ex.Message}",
                    backup, restored, ex);
            }
        }

        private static LegacyMigrationResult MigrateCore(string folder, string backup, ILogger? logger)
        {
            var converted = new Dictionary<string, int>();
            var skipped = 0;

            foreach (var typeName in MigratedTypeFolders)
            {
                var dir = Path.Combine(folder, typeName);
                if (!Directory.Exists(dir)) continue;

                var type = SignalKeyTypes.All.First(t => t.Name == typeName);
                var count = 0;
                foreach (var file in Directory.EnumerateFiles(dir, "*.json").ToList())
                {
                    var fileName = Path.GetFileNameWithoutExtension(file);
                    // an even older variant also carried the type as a prefix inside the sub-folder ("session/session-<id>.json")
                    if (fileName.StartsWith(typeName + "-", StringComparison.Ordinal)) fileName = fileName[(typeName.Length + 1)..];
                    // '/' was escaped as "__" by the old store, exactly like Baileys' fixFileName; ids have no other special characters
                    var target = FileNameCodec.SafeCombine(folder, $"{typeName}-{fileName}.json");

                    byte[] content;
                    try
                    {
                        var text = File.ReadAllText(file, Encoding.UTF8).TrimStart('﻿');
                        content = type.EncodeObject(type.DecodeObject(Encoding.UTF8.GetBytes(text)));
                    }
                    catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException or ArgumentException)
                    {
                        // unreadable files were already treated as absent by the old store; keep them in the backup only
                        logger?.Warn($"Skipping unreadable legacy file '{file}': {ex.Message}");
                        skipped++;
                        File.Delete(file);
                        continue;
                    }

                    // a new-layout file for the same id (left by an interrupted earlier attempt) is newer: keep it
                    if (!File.Exists(target))
                        AtomicFile.WriteAllBytesAsync(target, content, CancellationToken.None).GetAwaiter().GetResult();
                    File.Delete(file);
                    count++;
                }
                converted[typeName] = count;
                RemoveIfEmpty(dir);
            }

            var dropped = 0;
            foreach (var typeName in DroppedTypeFolders)
            {
                var dir = Path.Combine(folder, typeName);
                if (!Directory.Exists(dir)) continue;
                dropped += Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
                Directory.Delete(dir, recursive: true);
            }
            if (dropped > 0)
                logger?.Warn($"Dropped {dropped} legacy sender-key file(s); sender keys are re-synchronised through distribution messages");

            var credsRewritten = RewriteCreds(folder, logger);

            File.WriteAllText(Path.Combine(folder, MarkerFileName), LayoutVersion, new UTF8Encoding(false));

            return new LegacyMigrationResult
            {
                Migrated = true,
                BackupPath = backup,
                ConvertedFiles = converted,
                DroppedSenderKeyFiles = dropped,
                SkippedUnreadableFiles = skipped,
                CredsRewritten = credsRewritten
            };
        }

        private static bool RewriteCreds(string folder, ILogger? logger)
        {
            var credsPath = Path.Combine(folder, MultiFileAuthState.CredsFileName);
            if (!File.Exists(credsPath)) return false;

            AuthenticationCreds? creds;
            try { creds = AuthenticationCreds.Deserialize(File.ReadAllText(credsPath, Encoding.UTF8)); }
            catch (System.Text.Json.JsonException ex)
            {
                logger?.Warn($"creds.json is unreadable and was left untouched: {ex.Message}");
                return false;
            }
            if (creds == null) return false;

            var previous = credsPath + ".bak";
            if (!File.Exists(previous)) File.Copy(credsPath, previous);
            AtomicFile.WriteAllBytesAsync(credsPath, AuthCredsSerializer.SerializeToUtf8Bytes(creds), CancellationToken.None).GetAwaiter().GetResult();
            return true;
        }

        private static void RemoveIfEmpty(string dir)
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }

        // ---- backup / restore ------------------------------------------------------------------------------------------

        private static string CreateBackup(string folder, ILogger? logger)
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var backup = $"{folder}.bak-{stamp}";
            for (var i = 2; Directory.Exists(backup); i++) backup = $"{folder}.bak-{stamp}-{i}";

            try
            {
                CopyDirectory(folder, backup);
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true); } catch { /* best effort */ }
                throw new IOException($"Could not back up '{folder}' to '{backup}' before migrating it; nothing was changed: {ex.Message}", ex);
            }
            logger?.Info($"Backed up '{folder}' to '{backup}' before migrating");
            return backup;
        }

        private static bool TryRestore(string folder, string backup, ILogger? logger)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                CopyDirectory(backup, folder);
                logger?.Warn($"Migration failed; '{folder}' was restored from '{backup}'");
                return true;
            }
            catch (Exception ex)
            {
                logger?.Error(ex, $"Migration failed and restoring '{folder}' from '{backup}' failed as well");
                return false;
            }
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                // open with sharing so a database file another component still holds open can be copied
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(Path.Combine(target, Path.GetFileName(file)), FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
