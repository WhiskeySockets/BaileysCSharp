using System.Collections.Concurrent;
using System.Text.Json;
using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    public sealed class FileSignalKeyStoreOptions
    {
        /// <summary>Rename unparseable key files to <c>*.corrupt</c> instead of leaving them in place.</summary>
        public bool QuarantineCorruptFiles { get; set; }

        /// <summary>Convert a folder in the legacy layout (sub-folder per key type) when <see cref="MultiFileAuthState.OpenAsync"/> opens it. Default true.</summary>
        public bool MigrateLegacyLayout { get; set; } = true;
    }

    /// <summary>
    /// <see cref="ISignalKeyStore"/> in the Baileys <c>useMultiFileAuthState</c> layout: one
    /// <c>{type}-{id}.json</c> file per key in a single folder. Per-file locking, atomic writes,
    /// deletion removes the file. Single-process only.
    /// </summary>
    public sealed class FileSignalKeyStore : ISignalKeyStore, IListableSignalKeyStore
    {
        public bool CanListIds => true;

        /// <summary>Ids of the <c>{type}-{id}.json</c> files of a type. Only valid for types whose ids are not rewritten by the file name codec (<c>message-secret</c>).</summary>
        public async IAsyncEnumerable<string> ListIdsAsync(SignalKeyType type, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            var prefix = type.Name + "-";
            // a type whose name extends this one (sender-key / sender-key-memory) owns its own files
            var longer = SignalKeyTypes.All.Where(t => t.Name.Length > type.Name.Length && t.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(t => t.Name + "-").ToList();
            foreach (var file in Directory.EnumerateFiles(_folder, prefix + "*.json").ToList())
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (longer.Any(l => name.StartsWith(l, StringComparison.Ordinal))) continue;
                yield return name[prefix.Length..^".json".Length];
            }
        }

        private readonly string _folder;
        private readonly ILogger? _logger;
        private readonly FileSignalKeyStoreOptions _options;
        // Like Baileys' module-level map, entries are never evicted; one small semaphore per file ever touched.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

        public FileSignalKeyStore(string folder, ILogger? logger = null, FileSignalKeyStoreOptions? options = null)
        {
            _folder = folder;
            _logger = logger;
            _options = options ?? new FileSignalKeyStoreOptions();
            Directory.CreateDirectory(folder);
        }

        public string Folder => _folder;

        internal string PathFor(SignalKeyType type, string id)
            => FileNameCodec.SafeCombine(_folder, FileNameCodec.KeyFileName(type, id));

        public async ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class
        {
            var found = new Dictionary<string, T>();
            var tasks = ids.Distinct().Select(async id => (id, value: await ReadAsync(type, id, ct).ConfigureAwait(false))).ToArray();
            foreach (var (id, value) in await Task.WhenAll(tasks).ConfigureAwait(false))
                if (value != null) found[id] = value;
            return found;
        }

        public async ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
        {
            var tasks = data.Entries.Select(e => e.Value == null
                ? DeleteAsync(PathFor(e.Type, e.Id), ct)
                : WriteAsync(PathFor(e.Type, e.Id), e.Type.EncodeObject(e.Value), ct)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>Deletes every key file ({type}-*.json for the known types); other files such as creds.json are kept.</summary>
        public async ValueTask ClearAsync(CancellationToken ct = default)
        {
            foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
            {
                var name = Path.GetFileName(file);
                if (SignalKeyTypes.All.Any(t => name.StartsWith(t.Name + "-", StringComparison.Ordinal)))
                    await DeleteAsync(file, ct).ConfigureAwait(false);
            }
        }

        private async Task<T?> ReadAsync<T>(SignalKeyType<T> type, string id, CancellationToken ct) where T : class
        {
            var path = PathFor(type, id);
            var gate = GateFor(path);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // a missing key is the normal case (first lookup of a session/mapping); check first so it is not an exception
                if (!File.Exists(path)) return null;

                byte[] bytes;
                try { bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }

                try
                {
                    return type.Codec.Decode(bytes);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                {
                    _logger?.Error(ex, $"Corrupt key file '{Path.GetFileName(path)}', treating as absent");
                    if (_options.QuarantineCorruptFiles)
                    {
                        try { File.Move(path, path + ".corrupt", overwrite: true); }
                        catch (IOException qex) { _logger?.Warn($"Could not quarantine '{Path.GetFileName(path)}': {qex.Message}"); }
                    }
                    return null;
                }
            }
            finally { gate.Release(); }
        }

        internal async Task WriteAsync(string path, byte[] content, CancellationToken ct)
        {
            var gate = GateFor(path);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { await AtomicFile.WriteAllBytesAsync(path, content, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        }

        private async Task DeleteAsync(string path, CancellationToken ct)
        {
            var gate = GateFor(path);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { File.Delete(path); } // File.Delete ignores a missing file
            finally { gate.Release(); }
        }

        internal SemaphoreSlim GateFor(string path) => _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
    }
}
