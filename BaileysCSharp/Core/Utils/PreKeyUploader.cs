using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Pre-key upload, key-bundle digest and signed pre-key rotation (Baileys <c>socket.ts</c>: <c>uploadPreKeys</c>,
    /// <c>uploadPreKeysToServerIfRequired</c>, <c>digestKeyBundle</c>, <c>rotateSignedPreKey</c>). Transport and event emission are injected.
    /// </summary>
    internal sealed class PreKeyUploader
    {
        internal const int UploadRetries = 3;
        internal static readonly TimeSpan UploadTimeout = TimeSpan.FromMilliseconds(UPLOAD_TIMEOUT);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

        private readonly AuthenticationCreds creds;
        private readonly ISignalKeyStoreWithTransaction keys;
        private readonly Func<BinaryNode, CancellationToken, Task<BinaryNode>> query;
        private readonly Action emitCredsUpdate;
        private readonly Func<string> generateTag;
        private readonly TimeProvider time;
        private readonly DefaultLogger logger;
        private readonly object gate = new();
        private Task? inFlight;

        public PreKeyUploader(
            AuthenticationCreds creds,
            ISignalKeyStoreWithTransaction keys,
            Func<BinaryNode, CancellationToken, Task<BinaryNode>> query,
            Action emitCredsUpdate,
            Func<string> generateTag,
            TimeProvider time,
            DefaultLogger logger)
        {
            this.creds = creds;
            this.keys = keys;
            this.query = query;
            this.emitCredsUpdate = emitCredsUpdate;
            this.generateTag = generateTag;
            this.time = time;
            this.logger = logger;
        }

        public static BinaryNode BuildCountNode(string id) => new("iq")
        {
            attrs = new Dictionary<string, string>
            {
                { "id", id },
                { "xmlns", "encrypt" },
                { "type", "get" },
                { "to", S_WHATSAPP_NET },
            },
            content = new BinaryNode[] { new BinaryNode("count") }
        };

        public static BinaryNode BuildDigestNode() => new("iq")
        {
            attrs = new Dictionary<string, string> { { "to", S_WHATSAPP_NET }, { "type", "get" }, { "xmlns", "encrypt" } },
            content = new BinaryNode[] { new BinaryNode("digest") }
        };

        public static BinaryNode BuildRotateNode(SignedPreKey signedPreKey) => new("iq")
        {
            attrs = new Dictionary<string, string> { { "to", S_WHATSAPP_NET }, { "type", "set" }, { "xmlns", "encrypt" } },
            content = new BinaryNode[]
            {
                new BinaryNode("rotate") { content = new BinaryNode[] { ValidateConnectionUtil.XmppSignedPreKey(signedPreKey) } }
            }
        };

        public async Task<int> GetAvailablePreKeysOnServerAsync(CancellationToken ct = default)
        {
            var result = await query(BuildCountNode(generateTag()), ct).ConfigureAwait(false);
            var countChild = GetBinaryNodeChild(result, "count");
            return int.Parse(countChild!.attrs["value"], System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Generates and uploads pre-keys. Concurrent callers await the same in-flight upload (the first caller's count wins).</summary>
        public Task UploadPreKeysAsync(int count = MIN_PREKEY_COUNT)
        {
            lock (gate)
            {
                if (inFlight != null)
                {
                    logger.Debug("Pre-key upload already in progress, waiting for completion");
                    return inFlight;
                }
                return inFlight = Task.Run(() => RunUploadAsync(count));
            }
        }

        private async Task RunUploadAsync(int count)
        {
            try
            {
                using var cts = new CancellationTokenSource(UploadTimeout, time);
                try
                {
                    await UploadLogicAsync(count, 0, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    throw new Boom("Pre-key upload timeout", new BoomData(408));
                }
            }
            finally
            {
                lock (gate) { inFlight = null; }
            }
        }

        private async Task UploadLogicAsync(int count, int retryCount, CancellationToken ct)
        {
            while (true)
            {
                logger.Info(new { count, retryCount }, "uploading pre-keys");

                // generate and save pre-keys atomically (prevents id collisions on retry)
                var node = await keys.TransactionAsync(async () =>
                {
                    var n = await ValidateConnectionUtil.GetNextPreKeysNode(creds, keys, (uint)count).ConfigureAwait(false);
                    // update credentials immediately to prevent duplicate ids on retry
                    emitCredsUpdate();
                    return n;
                }, creds.Me?.ID ?? "upload-pre-keys", ct).ConfigureAwait(false);

                // upload outside the transaction: may fail without affecting the local keys
                try
                {
                    await query(node, ct).ConfigureAwait(false);
                    logger.Info(new { count }, "uploaded pre-keys successfully");
                    return;
                }
                catch (Exception uploadError) when (uploadError is not OperationCanceledException)
                {
                    logger.Error(new { uploadError = uploadError.Message, count }, "Failed to upload pre-keys to server");
                    if (retryCount >= UploadRetries)
                    {
                        throw;
                    }

                    var backoff = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, retryCount), MaxBackoff.TotalSeconds));
                    logger.Info($"Retrying pre-key upload in {backoff.TotalMilliseconds}ms");
                    await Task.Delay(backoff, time, ct).ConfigureAwait(false);
                    retryCount++;
                }
            }
        }

        private async Task<(bool exists, int currentPreKeyId)> VerifyCurrentPreKeyExistsAsync()
        {
            var currentPreKeyId = creds.NextPreKeyId - 1;
            if (currentPreKeyId <= 0)
            {
                return (false, 0);
            }
            var preKey = await keys.GetOneAsync(SignalKeyTypes.PreKey, currentPreKeyId.ToString()).ConfigureAwait(false);
            return (preKey != null, currentPreKeyId);
        }

        /// <summary>Server count check: uploads when the server runs low or our latest pre-key is missing locally. Never throws (as Baileys).</summary>
        public async Task UploadPreKeysToServerIfRequiredAsync()
        {
            try
            {
                var preKeyCount = await GetAvailablePreKeysOnServerAsync().ConfigureAwait(false);
                var count = preKeyCount == 0 ? INITIAL_PREKEY_COUNT : MIN_PREKEY_COUNT;
                var (currentPreKeyExists, currentPreKeyId) = await VerifyCurrentPreKeyExistsAsync().ConfigureAwait(false);

                logger.Info($"{preKeyCount} pre-keys found on server");
                logger.Info($"Current prekey ID: {currentPreKeyId}, exists in storage: {currentPreKeyExists}");

                var lowServerCount = preKeyCount <= count;
                var missingCurrentPreKey = !currentPreKeyExists && currentPreKeyId > 0;

                if (lowServerCount || missingCurrentPreKey)
                {
                    var reasons = new List<string>();
                    if (lowServerCount) reasons.Add($"server count low ({preKeyCount})");
                    if (missingCurrentPreKey) reasons.Add($"current prekey {currentPreKeyId} missing from storage");
                    logger.Info($"Uploading PreKeys due to: {string.Join(", ", reasons)}");
                    await UploadPreKeysAsync(count).ConfigureAwait(false);
                }
                else
                {
                    logger.Info($"PreKey validation passed - Server: {preKeyCount}, Current prekey {currentPreKeyId} exists");
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // don't throw: the connection continues even if the pre-key check fails
                logger.Error(new { error = error.Message }, "Failed to check/upload pre-keys during initialization");
            }
        }

        /// <summary>Validates the key bundle on the server; without a digest node uploads pre-keys and throws.</summary>
        public async Task DigestKeyBundleAsync(CancellationToken ct = default)
        {
            var res = await query(BuildDigestNode(), ct).ConfigureAwait(false);
            var digestNode = GetBinaryNodeChild(res, "digest");
            if (digestNode == null)
            {
                await UploadPreKeysAsync().ConfigureAwait(false);
                throw new InvalidOperationException("encrypt/get digest returned no digest node");
            }
        }

        /// <summary>Rotates our signed pre-key on the server and persists the new one in creds.</summary>
        public async Task RotateSignedPreKeyAsync(CancellationToken ct = default)
        {
            var newId = (creds.SignedPreKey?.KeyId ?? 0) + 1;
            var skey = AuthenticationUtils.SignedKeyPair(creds.SignedIdentityKey, newId);
            await query(BuildRotateNode(skey), ct).ConfigureAwait(false);
            // persist the new signed pre-key in creds
            creds.SignedPreKey = skey;
            emitCredsUpdate();
        }
    }
}
