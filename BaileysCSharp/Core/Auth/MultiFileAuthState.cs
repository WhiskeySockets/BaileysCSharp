using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>
    /// Folder-based auth state compatible with Baileys <c>useMultiFileAuthState</c>:
    /// <c>creds.json</c> plus <c>{type}-{id}.json</c> key files (see <see cref="FileSignalKeyStore"/>).
    /// Additive for now: it does not yet replace the legacy <see cref="AuthenticationState"/>/<see cref="FileKeyStore"/>.
    /// </summary>
    public sealed class MultiFileAuthState : IAsyncDisposable
    {
        public const string CredsFileName = "creds.json";

        private readonly FileSignalKeyStore _keys;
        private readonly SemaphoreSlim _credsGate = new(1, 1);
        private readonly string _credsPath;

        private MultiFileAuthState(string folder, AuthenticationCreds creds, FileSignalKeyStore keys)
        {
            Folder = folder;
            Creds = creds;
            _keys = keys;
            _credsPath = Path.Combine(folder, CredsFileName);
        }

        public string Folder { get; }
        public AuthenticationCreds Creds { get; }
        public ISignalKeyStore Keys => _keys;

        /// <summary>Baileys <c>useMultiFileAuthState(folder)</c>.</summary>
        public static async Task<MultiFileAuthState> OpenAsync(string folder, ILogger? logger = null, FileSignalKeyStoreOptions? options = null, CancellationToken ct = default)
        {
            if (File.Exists(folder))
                throw new InvalidOperationException($"found something that is not a directory at {folder}, either delete it or specify a different location");
            Directory.CreateDirectory(folder);

            var credsPath = Path.Combine(folder, CredsFileName);
            AuthenticationCreds? creds = null;
            if (File.Exists(credsPath))
            {
                try
                {
                    creds = AuthenticationCreds.Deserialize(await File.ReadAllTextAsync(credsPath, ct).ConfigureAwait(false));
                }
                catch (System.Text.Json.JsonException ex)
                {
                    // Baileys treats an unreadable creds.json as absent and re-initialises (pairing again).
                    logger?.Error(ex, $"Unreadable {CredsFileName}, starting with fresh credentials");
                }
            }

            creds ??= AuthenticationUtils.InitAuthCreds();
            return new MultiFileAuthState(folder, creds, new FileSignalKeyStore(folder, logger, options));
        }

        /// <summary>Writes creds.json atomically (Baileys <c>saveCreds</c>). Uses the current <see cref="AuthenticationCreds"/> serializer.</summary>
        public async Task SaveCredsAsync(CancellationToken ct = default)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(AuthenticationCreds.Serialize(Creds));
            await _credsGate.WaitAsync(ct).ConfigureAwait(false);
            try { await AtomicFile.WriteAllBytesAsync(_credsPath, bytes, ct).ConfigureAwait(false); }
            finally { _credsGate.Release(); }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
