using BaileysCSharp.Core.Signal.LibSignal;
using Google.Protobuf;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using static BaileysCSharp.Core.Utils.CryptoUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>
    /// Which pairwise ratchet of a peer a session operation uses (Baileys <c>sessionScope</c>). Status publications use their own
    /// ratchet with a peer, stored beside the chat row under the id <c>{address}_status</c>.
    /// </summary>
    public enum SessionScope
    {
        Default,
        Status,
    }

    /// <summary>
    /// Adapter between the libsignal-style session/group layer and the creds + <see cref="ISignalKeyStore"/>
    /// (Baileys <c>Signal/libsignal.ts</c> <c>SignalStorage</c>).
    /// </summary>
    public class SignalStorage
    {
        public SignalStorage(AuthenticationState auth, ISignalKeySource? keySource = null)
        {
            Creds = auth.Creds;
            Keys = auth.Keys;
            KeySource = keySource ?? RandomSignalKeySource.Instance;
        }

        /// <summary>Optional logger used by the session layer for non-fatal protocol warnings.</summary>
        public ILogger? Logger { get; set; }

        /// <summary>Source of fresh keys (random by default; replace in tests for deterministic vectors).</summary>
        public ISignalKeySource KeySource { get; set; }

        /// <summary>Per-address / per-sender-key serialization of session and group operations.</summary>
        public AddressQueue Queue { get; } = new AddressQueue();

        /// <summary>The ratchet this storage reads and writes (<see cref="SessionScope.Default"/> unless made by <see cref="ForScope"/>).</summary>
        public SessionScope Scope { get; private set; } = SessionScope.Default;

        /// <summary>
        /// A view of this storage whose session rows are those of <paramref name="scope"/> (Baileys <c>scopedSignalStore</c>). Everything else
        /// (identity keys, pre-keys, sender keys, the address queue) is shared, so an identity replacement seen through either scope clears both rows.
        /// </summary>
        public SignalStorage ForScope(SessionScope scope)
        {
            if (scope == Scope) return this;
            var view = (SignalStorage)MemberwiseClone();
            view.Scope = scope;
            return view;
        }

        /// <summary>Suffix of the status session row id (Baileys <c>statusSessionId</c>).</summary>
        internal const string StatusSessionSuffix = "_status";

        /// <summary>The key-store id of the session row of <paramref name="id"/> in <paramref name="scope"/>.</summary>
        internal static string SessionRowId(string id, SessionScope scope) => scope == SessionScope.Status ? id + StatusSessionSuffix : id;

        public AuthenticationCreds Creds { get; set; }
        public ISignalKeyStore Keys { get; set; }


        /// <summary>Trust on first use, as WhatsApp Web and Baileys: every identity is trusted (changes are detected by <see cref="SaveIdentityAsync"/>).</summary>
        public bool IsTrustedIdentity(string fqAddr, ByteString identityKey)
        {
            return true;
        }

        /// <summary>Baileys <c>loadIdentityKey</c>: the stored identity key of the signal address (resolved to its LID address), or null.</summary>
        public async Task<byte[]?> LoadIdentityKeyAsync(string id)
        {
            var wireJid = await ResolveLidSignalAddressAsync(id).ConfigureAwait(false);
            return await Keys.GetOneAsync(SignalKeyTypes.IdentityKey, wireJid).ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>saveIdentity</c>: stores the identity key of the signal address. When it differs from the stored one the session
        /// is dropped and the key replaced (returns true); a first-seen key is stored (TOFU, returns true); an unchanged key returns false.
        /// </summary>
        public async Task<bool> SaveIdentityAsync(string id, byte[] identityKey)
        {
            var wireJid = await ResolveLidSignalAddressAsync(id).ConfigureAwait(false);
            var existing = await Keys.GetOneAsync(SignalKeyTypes.IdentityKey, wireJid).ConfigureAwait(false);

            if (existing != null && !existing.AsSpan().SequenceEqual(identityKey))
            {
                // the chat and status ratchets with a peer share its identity key: a replaced identity clears both
                var set = new SignalDataSet()
                    .Set(SignalKeyTypes.Session, wireJid, null)
                    .Set(SignalKeyTypes.Session, SessionRowId(wireJid, SessionScope.Status), null)
                    .Set(SignalKeyTypes.IdentityKey, wireJid, identityKey);
                if (LegacyAddressId(wireJid) is { } legacy) set.Set(SignalKeyTypes.Session, legacy, null);
                await Keys.SetAsync(set).ConfigureAwait(false);
                return true;
            }

            if (existing == null)
            {
                await Keys.SetOneAsync(SignalKeyTypes.IdentityKey, wireJid, identityKey).ConfigureAwait(false);
                return true;
            }

            return false;
        }


        internal KeyPair LoadSignedPreKey(uint signedPreKeyId)
        {
            return Creds.SignedPreKey;
        }

        internal KeyPair GetOurIdentity()
        {
            return new KeyPair()
            {
                Private = Creds.SignedIdentityKey.Private,
                Public = GenerateSignalPubKey(Creds.SignedIdentityKey.Public),
            };
        }

        internal async Task<KeyPair?> LoadPreKeyAsync(uint preKeyId)
        {
            return await Keys.GetOneAsync(SignalKeyTypes.PreKey, preKeyId.ToString()).ConfigureAwait(false);
        }

        internal Task RemovePreKeyAsync(uint preKeyId)
        {
            return Keys.SetOneAsync(SignalKeyTypes.PreKey, preKeyId.ToString(), null).AsTask();
        }

        /// <summary>
        /// Id of the same session/sender key under the naming this library used before it followed Baileys for non-PN domains
        /// (<c>user.device</c> instead of <c>user_1.device</c>), or null when <paramref name="id"/> is a plain PN id.
        /// Sessions created by older versions for LID users are still found (and renamed on the next write).
        /// </summary>
        internal static string? LegacyAddressId(string id)
        {
            var dot = id.LastIndexOf('.');
            if (dot <= 0) return null;
            var name = id.Substring(0, dot);
            return StripDomainSuffix(name) is { } stripped ? stripped + id.Substring(dot) : null;
        }

        private static string? StripDomainSuffix(string name)
        {
            foreach (var suffix in new[] { "_1", "_128", "_129" })
            {
                if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                    return name.Substring(0, name.Length - suffix.Length);
            }
            return null;
        }

        /// <summary>Legacy form of a sender key id <c>{group}::{name}::{device}</c> (see <see cref="LegacyAddressId"/>).</summary>
        internal static string? LegacySenderKeyId(string id)
        {
            var parts = id.Split("::");
            if (parts.Length != 3) return null;
            return StripDomainSuffix(parts[1]) is { } stripped ? $"{parts[0]}::{stripped}::{parts[2]}" : null;
        }

        /// <summary>Stores the record as Baileys does: the UTF-8 JSON of the serialized record, as bytes.</summary>
        internal Task StoreSenderKeyAsync(string senderName, SenderKeyRecord senderMsg)
        {
            var set = new SignalDataSet().Set(SignalKeyTypes.SenderKey, senderName, senderMsg.SerializeToBytes());
            if (LegacySenderKeyId(senderName) is { } legacy) set.Set(SignalKeyTypes.SenderKey, legacy, null);
            return Keys.SetAsync(set).AsTask();
        }

        private async Task<byte[]?> LoadSenderKeyBytesAsync(string senderName)
        {
            var bytes = await Keys.GetOneAsync(SignalKeyTypes.SenderKey, senderName).ConfigureAwait(false);
            if (bytes == null && LegacySenderKeyId(senderName) is { } legacy)
            {
                bytes = await Keys.GetOneAsync(SignalKeyTypes.SenderKey, legacy).ConfigureAwait(false);
            }
            return bytes;
        }

        internal async Task<SenderKeyRecord> LoadSenderKeyAsync(string senderName)
        {
            var bytes = await LoadSenderKeyBytesAsync(senderName).ConfigureAwait(false);
            return bytes == null ? new SenderKeyRecord() : SenderKeyRecord.Deserialize(bytes);
        }

        /// <summary>The stored record, or null when no sender key exists (unlike <see cref="LoadSenderKeyAsync"/>, which yields an empty record).</summary>
        internal async Task<SenderKeyRecord?> LoadSenderKeyIfExistsAsync(string senderName)
        {
            var bytes = await LoadSenderKeyBytesAsync(senderName).ConfigureAwait(false);
            return bytes == null ? null : SenderKeyRecord.Deserialize(bytes);
        }

        internal async Task<bool> HasSenderKeyAsync(string senderName)
        {
            return await LoadSenderKeyBytesAsync(senderName).ConfigureAwait(false) != null;
        }

        /// <summary>The LID mapping used to resolve PN signal addresses to LID ones (set by <see cref="SignalRepository"/>); null disables resolution.</summary>
        public LidMappingStore? LidMapping { get; set; }

        /// <summary>
        /// Baileys <c>resolveLIDSignalAddress</c>: a PN (or hosted PN) address <c>user[_128].device</c> whose user has a known LID mapping
        /// becomes the address of the LID device, so sessions are always kept under the LID once it is known. LID addresses and
        /// users without a mapping are returned unchanged. A failing lookup falls back to the unresolved id.
        /// </summary>
        internal async Task<string> ResolveLidSignalAddressAsync(string id)
        {
            if (LidMapping == null) return id;

            var dot = id.LastIndexOf('.');
            if (dot <= 0) return id;

            var name = id.Substring(0, dot);
            var device = id.Substring(dot + 1);
            var nameParts = name.Split('_');
            var user = nameParts[0];
            var domainType = nameParts.Length > 1 && int.TryParse(nameParts[1], out var parsed) ? parsed : 0;

            if (domainType == JidUtils.Domains.Lid || domainType == JidUtils.Domains.HostedLid) return id;

            var pnJid = $"{user}{(device != "0" ? $":{device}" : "")}@{(domainType == JidUtils.Domains.Hosted ? "hosted" : "s.whatsapp.net")}";

            try
            {
                var lid = await LidMapping.GetLidForPnAsync(pnJid).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(lid))
                {
                    return new ProtocolAddress(lid).ToString();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger?.Warn(new { id, ex.Message }, "LID address resolution failed, using the PN address");
            }

            return id;
        }

        internal async Task<SessionRecord?> LoadSessionAsync(ProtocolAddress address)
        {
            var id = await ResolveLidSignalAddressAsync(address.ToString()).ConfigureAwait(false);
            var record = await Keys.GetOneAsync(SignalKeyTypes.Session, SessionRowId(id, Scope)).ConfigureAwait(false);
            if (record == null && Scope == SessionScope.Default && LegacyAddressId(id) is { } legacy)
            {
                record = await Keys.GetOneAsync(SignalKeyTypes.Session, legacy).ConfigureAwait(false);
            }
            return record;
        }

        internal async Task StoreSessionAsync(ProtocolAddress address, SessionRecord record)
        {
            var id = await ResolveLidSignalAddressAsync(address.ToString()).ConfigureAwait(false);
            var set = new SignalDataSet().Set(SignalKeyTypes.Session, SessionRowId(id, Scope), record);
            if (Scope == SessionScope.Default && LegacyAddressId(id) is { } legacy) set.Set(SignalKeyTypes.Session, legacy, null);
            await Keys.SetAsync(set).ConfigureAwait(false);
        }

        internal uint GetOurRegistrationId()
        {
            return (uint)Creds.RegistrationId;
        }
    }
}
