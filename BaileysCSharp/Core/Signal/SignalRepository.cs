using Google.Protobuf;
using Proto;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>Result of <see cref="SignalRepository.MigrateSessionAsync"/>: migrated sessions, skipped (no open session) and total candidates.</summary>
    public readonly record struct MigrateSessionResult(int Migrated, int Skipped, int Total);

    /// <summary>
    /// Socket-facing Signal operations (Baileys <c>makeLibSignalRepository</c>). Like Baileys, every encrypt/decrypt/session
    /// operation runs in a key-store transaction keyed by the peer jid (or the group), so the keys it touches are written
    /// together or not at all; inside an outer transaction (relayMessage) they join it.
    /// </summary>
    public class SignalRepository : IDisposable
    {
        public void Dispose()
        {
            _migratedSessions.Clear();
            LidMigrationLocks.Dispose();
            LidMapping.Dispose();
        }

        public SignalStorage Storage { get; set; }

        /// <summary>PN to LID mapping (Baileys <c>lidMapping</c>); the storage layer resolves PN session addresses through it.</summary>
        public LidMappingStore LidMapping { get; }

        /// <summary>
        /// Keyed lock around the "look up, store, migrate" sequence of a LID/PN mapping (Baileys <c>lidMigrationLocks</c>, H8): two parallel
        /// stanzas of one sender would otherwise both see a missing mapping and both migrate. Keys are <c>lid-migration:{jid}</c>.
        /// </summary>
        public ProcessingMutex LidMigrationLocks { get; } = new ProcessingMutex();

        private readonly ILogger _logger;
        // devices ("user.device") whose PN session was already moved to the LID address (Baileys migratedSessionCache)
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _migratedSessions = new();

        /// <param name="auth">Creds and key store. When the store has no transaction capability it is wrapped in a <see cref="TransactionalSignalKeyStore"/>.</param>
        /// <param name="pnToLid">USync fallback of the LID mapping store for PNs without a known LID.</param>
        public SignalRepository(AuthenticationState auth, ISignalKeySource? keySource = null, ILogger? logger = null,
            Func<IReadOnlyList<string>, Task<IReadOnlyList<Events.LidMapping>?>>? pnToLid = null, TimeProvider? timeProvider = null)
        {
            Auth = auth;
            _logger = logger ?? new DefaultLogger();
            Keys = auth.Keys as ISignalKeyStoreWithTransaction
                   ?? new TransactionalSignalKeyStore(auth.Keys, _logger);
            LidMapping = new LidMappingStore(Keys, _logger, pnToLid, timeProvider);
            Storage = new SignalStorage(new AuthenticationState { Creds = auth.Creds, Keys = Keys }, keySource) { Logger = logger, LidMapping = LidMapping };
        }

        /// <summary>
        /// Baileys <c>migrateSession</c>: moves the open PN sessions of all known devices of <paramref name="fromJid"/>'s user (the
        /// <c>device-list</c> key plus the device of <paramref name="fromJid"/>) to the LID address of <paramref name="toJid"/>, keeping each
        /// device. Idempotent; nothing happens when there is no stored device list or no session. Only PN to LID is supported.
        /// </summary>
        public async Task<MigrateSessionResult> MigrateSessionAsync(string fromJid, string toJid)
        {
            if (string.IsNullOrEmpty(fromJid) || (!JidUtils.IsLidUser(toJid) && !JidUtils.IsHostedLidUser(toJid)))
                return new MigrateSessionResult(0, 0, 0);

            if (!JidUtils.IsPnUser(fromJid) && !JidUtils.IsHostedPnUser(fromJid))
                return new MigrateSessionResult(0, 0, 1);

            var from = JidUtils.JidDecode(fromJid)!;
            var user = from.User;
            _logger.Debug(new { fromJid }, "bulk device migration - loading all user devices");

            var userDevices = await Keys.GetOneAsync(SignalKeyTypes.DeviceList, user).ConfigureAwait(false);
            if (userDevices == null)
                return new MigrateSessionResult(0, 0, 0);

            var devices = userDevices.ToList();
            var fromDeviceStr = (from.Device ?? 0).ToString();
            if (!devices.Contains(fromDeviceStr))
                devices.Add(fromDeviceStr);

            var uncached = devices.Where(d => !_migratedSessions.ContainsKey($"{user}.{d}")).ToList();
            // the chat row and the status row of a device are separate rows and each moves on its own (Baileys migrateSession)
            var sessionIds = uncached.SelectMany(d => new[] { $"{user}.{d}", SignalStorage.SessionRowId($"{user}.{d}", SessionScope.Status) }).ToList();
            var existing = await Keys.GetAsync(SignalKeyTypes.Session, sessionIds).ConfigureAwait(false);

            var deviceJids = new List<string>();
            foreach (var device in uncached)
            {
                if (!existing.ContainsKey($"{user}.{device}") && !existing.ContainsKey(SignalStorage.SessionRowId($"{user}.{device}", SessionScope.Status))) continue;
                if (!int.TryParse(device, out var deviceNum)) continue;

                var jid = deviceNum == 0 ? $"{user}@s.whatsapp.net" : $"{user}:{deviceNum}@s.whatsapp.net";
                if (deviceNum == 99) jid = $"{user}:99@hosted";
                deviceJids.Add(jid);
            }

            _logger.Debug(new { fromJid, totalDevices = devices.Count, devicesWithSessions = deviceJids.Count, devices = deviceJids },
                "bulk device migration complete - all user devices processed");

            var toUser = JidUtils.JidDecode(toJid)?.User;
            return await Keys.TransactionAsync(async () =>
            {
                var ops = deviceJids.Select(jid =>
                {
                    var lidWithDevice = JidUtils.TransferDevice(jid, toJid);
                    return (PnUser: user, DeviceId: JidUtils.JidDecode(jid)!.Device ?? 0,
                        FromAddr: new ProtocolAddress(jid).ToString(), ToAddr: new ProtocolAddress(lidWithDevice).ToString());
                }).ToList();

                var rows = new List<(string From, string To, uint DeviceId)>();
                foreach (var op in ops)
                {
                    foreach (var scope in new[] { SessionScope.Default, SessionScope.Status })
                    {
                        rows.Add((SignalStorage.SessionRowId(op.FromAddr, scope), SignalStorage.SessionRowId(op.ToAddr, scope), op.DeviceId));
                    }
                }

                var pnSessions = await Keys.GetAsync(SignalKeyTypes.Session, rows.Select(r => r.From).Distinct().ToList()).ConfigureAwait(false);

                var updates = new SignalDataSet();
                var migratedDevices = new HashSet<uint>();
                foreach (var row in rows)
                {
                    if (pnSessions.TryGetValue(row.From, out var session) && session.HaveOpenSession())
                    {
                        updates.Set(SignalKeyTypes.Session, row.To, session);
                        updates.Set(SignalKeyTypes.Session, row.From, null);
                        migratedDevices.Add(row.DeviceId);
                    }
                }

                if (!updates.IsEmpty)
                {
                    await Keys.SetAsync(updates).ConfigureAwait(false);
                    _logger.Debug(new { migratedSessions = migratedDevices.Count }, "bulk session migration complete");
                    foreach (var deviceId in migratedDevices)
                        _migratedSessions[$"{user}.{deviceId}"] = true;
                }

                return new MigrateSessionResult(migratedDevices.Count, ops.Count - migratedDevices.Count, ops.Count);
            }, $"migrate-{deviceJids.Count}-sessions-{toUser}").ConfigureAwait(false);
        }
        public AuthenticationState Auth { get; }

        /// <summary>The (transaction capable) key store used by this repository.</summary>
        public ISignalKeyStoreWithTransaction Keys { get; }

        public Task<byte[]> DecryptGroupMessageAsync(string group, string authorJid, byte[] content)
        {
            var senderName = JidToSignalSenderKeyName(group, authorJid);
            var session = new GroupCipher(Storage, senderName);
            return Keys.TransactionAsync(() => session.DecryptAsync(content), group);
        }

        public Task<CipherMessage> EncryptMessageAsync(string jid, byte[] data)
        {
            var address = new ProtocolAddress(jid);
            var cipher = new SessionCipher(Storage, address);

            return Keys.TransactionAsync(async () =>
            {
                var enc = await cipher.EncryptAsync(data).ConfigureAwait(false);
                return new CipherMessage(enc.Type == 3 ? "pkmsg" : "msg", enc.Data);
            }, jid);
        }

        /// <summary>Baileys <c>extractIdentityFromPkmsg</c>: the 33-byte identity key of a version 3 PreKeyWhisperMessage, null when absent or unparsable.</summary>
        internal static byte[]? ExtractIdentityFromPkmsg(byte[]? ciphertext)
        {
            try
            {
                if (ciphertext == null || ciphertext.Length < 2) return null;
                if ((ciphertext[0] & 0xf) != 3) return null;
                var proto = Textsecure.PreKeyWhisperMessage.Parser.ParseFrom(ciphertext.AsSpan(1).ToArray());
                return proto.IdentityKey.Length == 33 ? proto.IdentityKey.ToByteArray() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <param name="scope">The ratchet to decrypt with; <see cref="SessionScope.Status"/> reads the separate <c>{address}_status</c> row (Baileys <c>sessionScope</c>).</param>
        public async Task<byte[]> DecryptMessageAsync(string user, string type, byte[] ciphertext, SessionScope scope = SessionScope.Default)
        {
            var addr = new ProtocolAddress(user);
            var session = new SessionCipher(Storage.ForScope(scope), addr);

            // Baileys: save the sender's identity key before decrypting (outside the transaction) to detect identity changes
            if (type == "pkmsg")
            {
                var identityKey = ExtractIdentityFromPkmsg(ciphertext);
                if (identityKey != null)
                {
                    var addrStr = addr.ToString();
                    var changed = await Storage.SaveIdentityAsync(addrStr, identityKey).ConfigureAwait(false);
                    if (changed)
                    {
                        _logger.Info(new { jid = user, addr = addrStr }, "identity key changed or new contact, session will be re-established");
                    }
                }
            }

            return await Keys.TransactionAsync(() => type == "pkmsg"
                ? session.DecryptPreKeyWhisperMessageAsync(ciphertext)
                : session.DecryptWhisperMessageAsync(ciphertext), user).ConfigureAwait(false);
        }

        public Task ProcessSenderKeyDistributionMessageAsync(string author, Message.Types.SenderKeyDistributionMessage senderKeyDistributionMessage)
        {
            var builder = new GroupSessionBuilder(Storage);
            var senderName = JidToSignalSenderKeyName(senderKeyDistributionMessage.GroupId, author);
            var serialized = senderKeyDistributionMessage.AxolotlSenderKeyDistributionMessage.ToByteArray();
            if (serialized.Length < 2)
            {
                throw new GroupCipherException("SenderKeyDistributionMessage too short");
            }
            var senderMsg = Proto.SenderKeyDistributionMessage.Parser.ParseFrom(serialized.AsSpan(1).ToArray());
            // Storage.LoadSenderKey yields an empty record when none exists; an existing record is kept and the
            // distributed state is added to it (resetting it would drop the sender's earlier chain keys).
            return Keys.TransactionAsync(() => builder.ProcessAsync(senderName, senderMsg), senderKeyDistributionMessage.GroupId);
        }

        /// <summary>Baileys <c>getSessionInfo</c>: registration id and base key of the open session with <paramref name="jid"/>, null when there is none.</summary>
        public async Task<(uint RegistrationId, byte[] BaseKey)?> GetSessionInfoAsync(string jid)
        {
            var record = await Storage.LoadSessionAsync(new ProtocolAddress(jid)).ConfigureAwait(false);
            var open = record?.GetOpenSession();
            if (open?.IndexInfo?.BaseKey == null)
            {
                return null;
            }
            return (open.RegistrationId, open.IndexInfo.BaseKey);
        }

        /// <summary>Baileys <c>validateSession</c>: true when an open session with <paramref name="jid"/> exists in <paramref name="scope"/>.</summary>
        public async Task<bool> ValidateSessionAsync(string jid, SessionScope scope = SessionScope.Default)
        {
            try
            {
                var record = await Storage.ForScope(scope).LoadSessionAsync(new ProtocolAddress(jid)).ConfigureAwait(false);
                return record?.GetOpenSession() != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Deletes the stored session with <paramref name="jid"/> so the next send/retry builds a fresh one. Without a <paramref name="scope"/>
        /// both ratchets go (callers reset a device, not one channel); an explicit scope clears only that row (Baileys <c>deleteSession</c>).
        /// </summary>
        public Task DeleteSessionAsync(string jid, SessionScope? scope = null) => DeleteSessionsAsync([jid], scope);

        /// <summary>Baileys <c>deleteSession(jids, scope)</c>: the rows of each jid's wire address (a PN with a known LID resolves to the LID address).</summary>
        public async Task DeleteSessionsAsync(IEnumerable<string> jids, SessionScope? scope = null)
        {
            var set = new SignalDataSet();
            foreach (var jid in jids)
            {
                var id = await Storage.ResolveLidSignalAddressAsync(new ProtocolAddress(jid).ToString()).ConfigureAwait(false);
                if (scope != SessionScope.Status)
                {
                    set.Set(SignalKeyTypes.Session, id, null);
                    // a session still under the pre-Baileys naming goes with it
                    if (SignalStorage.LegacyAddressId(id) is { } legacy) set.Set(SignalKeyTypes.Session, legacy, null);
                }
                if (scope != SessionScope.Default)
                {
                    set.Set(SignalKeyTypes.Session, SignalStorage.SessionRowId(id, SessionScope.Status), null);
                }
            }

            if (set.IsEmpty) return;
            await Keys.SetAsync(set).ConfigureAwait(false);
        }

        internal Task InjectE2ESessionAsync(string jid, E2ESession session, SessionScope scope = SessionScope.Default)
        {
            var addr = new ProtocolAddress(jid);
            var sessionBuilder = new SessionBuilder(Storage.ForScope(scope), addr);
            return Keys.TransactionAsync(() => sessionBuilder.InitOutGoingAsync(session), jid);
        }

        /// <summary>Baileys <c>hasSenderKey</c>: whether a sender key of ours exists for <paramref name="group"/> under <paramref name="meId"/>.</summary>
        public async Task<bool> HasSenderKeyAsync(string group, string meId)
        {
            var record = await Storage.LoadSenderKeyAsync(JidToSignalSenderKeyName(group, meId)).ConfigureAwait(false);
            return !record.IsEmpty;
        }

        /// <summary>
        /// Baileys <c>getSenderKeyDistributionMessage</c>: our sender key for <paramref name="group"/> as the bytes of a distribution message
        /// (version byte 51 + protobuf), creating the key when there is none.
        /// </summary>
        public Task<byte[]> GetSenderKeyDistributionMessageAsync(string group, string meId)
        {
            var senderName = JidToSignalSenderKeyName(group, meId);
            var builder = new GroupSessionBuilder(Storage);
            return Keys.TransactionAsync(async () =>
            {
                var message = await builder.CreateAsync(senderName).ConfigureAwait(false);
                return new byte[] { 51 }.Concat(message.ToByteArray()).ToArray();
            }, group);
        }

        public Task<GroupCipherMessage> EncryptGroupMessageAsync(string group, string meId, byte[] bytes)
        {
            var senderName = JidToSignalSenderKeyName(group, meId);
            var builder = new GroupSessionBuilder(Storage);

            return Keys.TransactionAsync(async () =>
            {
                var senderKeyDistributionMessage = await builder.CreateAsync(senderName).ConfigureAwait(false);

                var session = new GroupCipher(Storage, senderName);
                var ciphertext = await session.EncryptAsync(bytes).ConfigureAwait(false);

                return new GroupCipherMessage()
                {
                    CipherText = ciphertext,
                    SenderKeyDistributionMessage = new byte[] { 51 }.Concat(senderKeyDistributionMessage.ToByteArray()).ToArray()
                };
            }, group);
        }
    }
}
