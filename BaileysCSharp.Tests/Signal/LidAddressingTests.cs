using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Proto;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>Signal address naming (jidToSignalProtocolAddress), PN to LID resolution at the storage layer, migrateSession and addressing context.</summary>
    public class LidAddressingTests
    {
        private const string PnJid = "27123456789@s.whatsapp.net";
        private const string LidJid = "150641817182376@lid";

        [TestCase("27123@s.whatsapp.net", "27123.0")]
        [TestCase("27123:5@s.whatsapp.net", "27123.5")]
        [TestCase("150641817182376@lid", "150641817182376_1.0")]
        [TestCase("150641817182376:13@lid", "150641817182376_1.13")]
        [TestCase("27123:99@hosted", "27123_128.99")]
        [TestCase("150641817182376:99@hosted.lid", "150641817182376_129.99")]
        [TestCase("27123_1:2@s.whatsapp.net", "27123_1.2")]
        public void Address_NamingMatchesBaileys(string jid, string expected)
        {
            Assert.That(new ProtocolAddress(jid).ToString(), Is.EqualTo(expected));
        }

        [Test]
        public void Address_Device99_OnlyForHostedDomains()
        {
            Assert.Throws<ArgumentException>(() => new ProtocolAddress("27123:99@s.whatsapp.net"));
            Assert.Throws<ArgumentException>(() => new ProtocolAddress("27123:99@lid"));
            Assert.Throws<ArgumentException>(() => new ProtocolAddress("@s.whatsapp.net"));
            Assert.Throws<ArgumentException>(() => new ProtocolAddress("not-a-jid"));
        }

        [Test]
        public void SenderKeyName_UsesSignalAddressName()
        {
            Assert.That(JidUtils.JidToSignalSenderKeyName("1-2@g.us", "27123:3@s.whatsapp.net"), Is.EqualTo("1-2@g.us::27123::3"));
            Assert.That(JidUtils.JidToSignalSenderKeyName("1-2@g.us", LidJid), Is.EqualTo("1-2@g.us::150641817182376_1::0"));
        }

        [Test]
        public void LegacyIds_StripTheDomainSuffixOnly()
        {
            Assert.That(SignalStorage.LegacyAddressId("150641817182376_1.0"), Is.EqualTo("150641817182376.0"));
            Assert.That(SignalStorage.LegacyAddressId("27123_128.99"), Is.EqualTo("27123.99"));
            Assert.That(SignalStorage.LegacyAddressId("27123.0"), Is.Null);
            Assert.That(SignalStorage.LegacySenderKeyId("g@g.us::150641817182376_1::0"), Is.EqualTo("g@g.us::150641817182376::0"));
            Assert.That(SignalStorage.LegacySenderKeyId("g@g.us::27123::0"), Is.Null);
        }

        private static (SignalRepository Repo, Party Me, Party Peer) NewRepo()
        {
            var me = Party.Create();
            var peer = Party.Create();
            return (new SignalRepository(me.Auth), me, peer);
        }

        private static async Task<SessionRecord> Establish(SignalRepository repo, Party peer, string jid)
        {
            await repo.InjectE2ESessionAsync(jid, peer.Bundle());
            return (await repo.Storage.LoadSessionAsync(new ProtocolAddress(jid)))!;
        }

        private static Task SetDevices(SignalRepository repo, string user, params string[] devices)
            => repo.Keys.SetOneAsync(SignalKeyTypes.DeviceList, user, devices).AsTask();

        private static async Task<bool> Has(SignalRepository repo, string id)
            => await repo.Keys.GetOneAsync(SignalKeyTypes.Session, id) != null;

        [Test]
        public async Task MigrateSession_MovesPnSessionToLidAddress()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, PnJid);
            await SetDevices(repo, "27123456789", "0");

            var result = await repo.MigrateSessionAsync(PnJid, LidJid);

            Assert.That(result, Is.EqualTo(new MigrateSessionResult(1, 0, 1)));
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
        }

        [Test]
        public async Task MigrateSession_MigratesAllKnownDevices_KeepingDeviceIds()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, PnJid);
            await Establish(repo, Party.Create(), "27123456789:7@s.whatsapp.net");
            await SetDevices(repo, "27123456789", "0", "7", "9");

            var result = await repo.MigrateSessionAsync("27123456789:7@s.whatsapp.net", LidJid);

            Assert.That(result.Migrated, Is.EqualTo(2));
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
            Assert.That(await Has(repo, "150641817182376_1.7"), Is.True);
            Assert.That(await Has(repo, "150641817182376_1.9"), Is.False, "device without a session is not invented");
            Assert.That(await Has(repo, "27123456789.7"), Is.False);
        }

        [Test]
        public async Task MigrateSession_IsIdempotent()
        {
            var (repo, _, peer) = NewRepo();
            var original = await Establish(repo, peer, PnJid);
            await SetDevices(repo, "27123456789", "0");

            await repo.MigrateSessionAsync(PnJid, LidJid);
            var second = await repo.MigrateSessionAsync(PnJid, LidJid);

            Assert.That(second.Migrated, Is.EqualTo(0));
            var migrated = await repo.Keys.GetOneAsync(SignalKeyTypes.Session, "150641817182376_1.0");
            Assert.That(migrated!.GetOpenSession()!.IndexInfo.BaseKey, Is.EqualTo(original.GetOpenSession()!.IndexInfo.BaseKey), "session content untouched by the second run");
        }

        [Test]
        public async Task MigrateSession_DoesNotOverwriteLidSessionWithNothing_WhenPnSessionAbsent()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, LidJid);
            await SetDevices(repo, "27123456789", "0");

            var result = await repo.MigrateSessionAsync(PnJid, LidJid);

            Assert.That(result.Migrated, Is.EqualTo(0));
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
        }

        [Test]
        public async Task MigrateSession_NoOp_WhenNoDeviceListOrNoSession()
        {
            var (repo, _, _) = NewRepo();
            Assert.That(await repo.MigrateSessionAsync(PnJid, LidJid), Is.EqualTo(new MigrateSessionResult(0, 0, 0)));

            await SetDevices(repo, "27123456789", "0", "2");
            Assert.That(await repo.MigrateSessionAsync(PnJid, LidJid), Is.EqualTo(new MigrateSessionResult(0, 0, 0)));
        }

        [Test]
        public async Task MigrateSession_OnlySupportsPnToLid()
        {
            var (repo, _, _) = NewRepo();
            Assert.That(await repo.MigrateSessionAsync(LidJid, PnJid), Is.EqualTo(new MigrateSessionResult(0, 0, 0)));
            Assert.That(await repo.MigrateSessionAsync(LidJid, LidJid), Is.EqualTo(new MigrateSessionResult(0, 0, 1)));
            Assert.That(await repo.MigrateSessionAsync("", LidJid), Is.EqualTo(new MigrateSessionResult(0, 0, 0)));
        }

        [Test]
        public async Task ExistingPnSession_IsUntouched_UntilAMappingIsLearned()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, PnJid);

            Assert.That(await Has(repo, "27123456789.0"), Is.True);
            Assert.That(await repo.ValidateSessionAsync(PnJid), Is.True);
            Assert.That(repo.Keys.IsInTransaction, Is.False);
        }

        [Test]
        public async Task AfterMapping_PnAddressResolvesToTheLidSession()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, PnJid);
            await SetDevices(repo, "27123456789", "0");
            await repo.LidMapping.StoreLidPnMappingsAsync([new LidMapping(PnJid, LidJid)]);
            await repo.MigrateSessionAsync(PnJid, LidJid);

            Assert.That(await repo.ValidateSessionAsync(PnJid), Is.True, "PN address resolves to the migrated LID session");
            Assert.That(await repo.ValidateSessionAsync(LidJid), Is.True);
            Assert.That((await repo.GetSessionInfoAsync(PnJid))!.Value.BaseKey, Is.EqualTo((await repo.GetSessionInfoAsync(LidJid))!.Value.BaseKey));
        }

        [Test]
        public async Task AfterMapping_NewSessionForPnJid_IsStoredUnderTheLidAddress()
        {
            var (repo, _, peer) = NewRepo();
            await repo.LidMapping.StoreLidPnMappingsAsync([new LidMapping(PnJid, LidJid)]);

            await repo.InjectE2ESessionAsync(PnJid, peer.Bundle());

            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
        }

        [Test]
        public async Task ResolveAddress_LeavesLidAndUnmappedAddressesAlone()
        {
            var (repo, _, _) = NewRepo();
            await repo.LidMapping.StoreLidPnMappingsAsync([new LidMapping(PnJid, LidJid)]);

            Assert.That(await repo.Storage.ResolveLidSignalAddressAsync("150641817182376_1.0"), Is.EqualTo("150641817182376_1.0"));
            Assert.That(await repo.Storage.ResolveLidSignalAddressAsync("27999.0"), Is.EqualTo("27999.0"));
            Assert.That(await repo.Storage.ResolveLidSignalAddressAsync("27123456789.4"), Is.EqualTo("150641817182376_1.4"));
            Assert.That(await repo.Storage.ResolveLidSignalAddressAsync("27123456789_128.99"), Is.EqualTo("150641817182376_129.99"));
        }

        [Test]
        public async Task LegacySessionUnderPreBaileysLidName_IsStillFound_AndRenamedOnWrite()
        {
            var (repo, _, peer) = NewRepo();
            var record = await Establish(repo, peer, PnJid);
            await repo.Keys.SetOneAsync(SignalKeyTypes.Session, "27123456789.0", null);
            // the layout earlier versions wrote for a LID peer: user.device without the domain suffix
            await repo.Keys.SetOneAsync(SignalKeyTypes.Session, "150641817182376.0", record);

            Assert.That(await repo.ValidateSessionAsync(LidJid), Is.True);
            Assert.That((await repo.GetSessionInfoAsync(LidJid))!.Value.BaseKey, Is.EqualTo(record.GetOpenSession()!.IndexInfo.BaseKey));

            await repo.Storage.StoreSessionAsync(new ProtocolAddress(LidJid), record);
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
            Assert.That(await Has(repo, "150641817182376.0"), Is.False, "legacy copy removed once rewritten under the canonical name");
        }

        [Test]
        public async Task LegacySenderKey_IsStillFound()
        {
            var (repo, _, _) = NewRepo();
            var record = new BaileysCSharp.Core.Signal.Group.SenderKeyRecord();
            await repo.Keys.SetOneAsync(SignalKeyTypes.SenderKey, "g@g.us::150641817182376::0", record.SerializeToBytes());

            Assert.That(await repo.Storage.HasSenderKeyAsync(JidUtils.JidToSignalSenderKeyName("g@g.us", LidJid)), Is.True);
        }

        [Test]
        public async Task DeleteSession_AlsoRemovesLegacyCopy()
        {
            var (repo, _, peer) = NewRepo();
            var record = await Establish(repo, peer, PnJid);
            await repo.Keys.SetOneAsync(SignalKeyTypes.Session, "150641817182376.0", record);

            await repo.DeleteSessionAsync(LidJid);

            Assert.That(await repo.ValidateSessionAsync(LidJid), Is.False);
        }

        // ---- addressing context (decode-wa-message.ts extractAddressingContext)

        private static BinaryNode Stanza(params (string K, string V)[] attrs)
        {
            var n = new BinaryNode("message");
            foreach (var (k, v) in attrs) n.attrs[k] = v;
            return n;
        }

        [Test]
        public void Addressing_LidMode_TakesPnAlternates()
        {
            var ctx = AddressingContext.Extract(Stanza(("from", "1-2@g.us"), ("participant", LidJid), ("addressing_mode", "lid"),
                ("participant_pn", PnJid), ("recipient_pn", "27999@s.whatsapp.net")));

            Assert.That(ctx, Is.EqualTo(new AddressingContext("lid", PnJid, "27999@s.whatsapp.net")));
        }

        [Test]
        public void Addressing_LidMode_SenderPnThenPeerRecipientPn()
        {
            Assert.That(AddressingContext.Extract(Stanza(("from", LidJid), ("addressing_mode", "lid"), ("sender_pn", PnJid))).SenderAlt, Is.EqualTo(PnJid));
            Assert.That(AddressingContext.Extract(Stanza(("from", LidJid), ("addressing_mode", "lid"), ("peer_recipient_pn", PnJid))).SenderAlt, Is.EqualTo(PnJid));
        }

        [Test]
        public void Addressing_PnMode_TakesLidAlternates()
        {
            var ctx = AddressingContext.Extract(Stanza(("from", PnJid), ("addressing_mode", "pn"), ("sender_lid", LidJid), ("recipient_lid", "55@lid")));
            Assert.That(ctx, Is.EqualTo(new AddressingContext("pn", LidJid, "55@lid")));

            Assert.That(AddressingContext.Extract(Stanza(("from", "1-2@g.us"), ("participant", PnJid), ("addressing_mode", "pn"), ("participant_lid", LidJid))).SenderAlt, Is.EqualTo(LidJid));
            Assert.That(AddressingContext.Extract(Stanza(("from", PnJid), ("addressing_mode", "pn"), ("peer_recipient_lid", LidJid))).SenderAlt, Is.EqualTo(LidJid));
        }

        [Test]
        public void Addressing_ModeDefaultsFromSenderServer()
        {
            Assert.That(AddressingContext.Extract(Stanza(("from", LidJid))).AddressingMode, Is.EqualTo("lid"));
            Assert.That(AddressingContext.Extract(Stanza(("from", PnJid))).AddressingMode, Is.EqualTo("pn"));
            Assert.That(AddressingContext.Extract(Stanza(("from", "1-2@g.us"), ("participant", LidJid))).AddressingMode, Is.EqualTo("lid"));
            Assert.That(AddressingContext.Extract(Stanza(("from", "1-2@g.us"), ("participant", PnJid), ("addressing_mode", "lid"))).AddressingMode, Is.EqualTo("lid"), "explicit attribute wins");
        }

        [Test]
        public void Addressing_NoAlternates_AreNull()
        {
            var ctx = AddressingContext.Extract(Stanza(("from", PnJid)));
            Assert.That(ctx.SenderAlt, Is.Null);
            Assert.That(ctx.RecipientAlt, Is.Null);
        }

        // ---- decoder (decodeMessageNode)

        private static MessageDecryptor Decode(BinaryNode stanza, string meId = "27000:3@s.whatsapp.net", string meLid = "777:3@lid")
            => MessageDecoder.DecryptMessageNode(stanza, meId, meLid, NewRepo().Repo, new BaileysCSharp.Core.Logging.DefaultLogger());

        [Test]
        public void Decode_LidGroupMessage_SetsParticipantAltAndMode()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", "1-2@g.us"), ("participant", LidJid), ("addressing_mode", "lid"), ("participant_pn", PnJid)));

            Assert.That(d.Msg.Key.RemoteJid, Is.EqualTo("1-2@g.us"));
            Assert.That(d.Msg.Key.Participant, Is.EqualTo(LidJid));
            Assert.That(d.Msg.Key.ParticipantAlt, Is.EqualTo(PnJid));
            Assert.That(d.Msg.Key.RemoteJidAlt, Is.Null);
            Assert.That(d.Msg.Key.AddressingMode, Is.EqualTo("lid"));
            Assert.That(d.Msg.Key.FromMe, Is.False);
            Assert.That(d.Author, Is.EqualTo(LidJid));
            Assert.That(d.Sender, Is.EqualTo("1-2@g.us"));
        }

        [Test]
        public void Decode_LidGroupMessage_FromMeViaLid()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", "1-2@g.us"), ("participant", "777:5@lid"), ("addressing_mode", "lid")));
            Assert.That(d.Msg.Key.FromMe, Is.True);
        }

        [Test]
        public void Decode_PnGroupMessage_SetsLidAlt()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", "1-2@g.us"), ("participant", PnJid), ("addressing_mode", "pn"), ("participant_lid", LidJid)));
            Assert.That(d.Msg.Key.ParticipantAlt, Is.EqualTo(LidJid));
            Assert.That(d.Msg.Key.AddressingMode, Is.EqualTo("pn"));
        }

        [Test]
        public void Decode_DirectLidChat_SetsRemoteJidAlt()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", LidJid), ("sender_pn", PnJid)));

            Assert.That(d.Msg.Key.RemoteJid, Is.EqualTo(LidJid));
            Assert.That(d.Msg.Key.RemoteJidAlt, Is.EqualTo(PnJid));
            Assert.That(d.Msg.Key.ParticipantAlt, Is.Null);
            Assert.That(d.Author, Is.EqualTo(LidJid));
            Assert.That(d.Sender, Is.EqualTo(LidJid));
        }

        [Test]
        public void Decode_SelfLidMessageWithRecipient_IsFromMe_AndChatIsRecipient()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", "777:2@lid"), ("recipient", LidJid), ("recipient_pn", PnJid)));
            Assert.That(d.Msg.Key.FromMe, Is.True);
            Assert.That(d.Msg.Key.RemoteJid, Is.EqualTo(LidJid));
            Assert.That(d.Msg.Status, Is.EqualTo(WebMessageInfo.Types.Status.ServerAck));
        }

        [Test]
        public void Decode_RecipientFromSomeoneElse_Throws()
        {
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => Decode(Stanza(("id", "M1"), ("from", LidJid), ("recipient", "5@lid"))));
        }

        [Test]
        public void Decode_HostedSenders_AreChats()
        {
            var d = Decode(Stanza(("id", "M1"), ("from", "150641817182376:99@hosted.lid")));
            Assert.That(d.Msg.Key.RemoteJid, Is.EqualTo("150641817182376:99@hosted.lid"));
            Assert.That(d.Author, Is.EqualTo("150641817182376:99@hosted.lid"));
        }

        [Test]
        public void Decode_PeerRoutedSelfStanzaWithoutRecipient_IsFromMe()
        {
            Assert.That(Decode(Stanza(("id", "M1"), ("from", "27000:3@s.whatsapp.net"))).Msg.Key.FromMe, Is.True);
            Assert.That(Decode(Stanza(("id", "M1"), ("from", "777:3@lid"))).Msg.Key.FromMe, Is.True);
        }

        [Test]
        public void Decode_MissingIdOrFrom_OrUnknownServer_Throws()
        {
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => Decode(Stanza(("from", PnJid))));
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => Decode(Stanza(("id", "M1"))));
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => Decode(Stanza(("id", "M1"), ("from", "x@call"))));
        }

        [Test]
        public async Task DecryptionJid_IsTheMappedLid_ForPnSenders()
        {
            var (repo, _, _) = NewRepo();
            Assert.That(await MessageDecryptor.GetDecryptionJidAsync(PnJid, repo), Is.EqualTo(PnJid));
            Assert.That(await MessageDecryptor.GetDecryptionJidAsync(LidJid, repo), Is.EqualTo(LidJid));
            Assert.That(await MessageDecryptor.GetDecryptionJidAsync("1:99@hosted.lid", repo), Is.EqualTo("1:99@hosted.lid"));

            await repo.LidMapping.StoreLidPnMappingsAsync([new LidMapping(PnJid, LidJid)]);
            Assert.That(await MessageDecryptor.GetDecryptionJidAsync("27123456789:2@s.whatsapp.net", repo), Is.EqualTo("150641817182376:2@lid"));
        }

        [Test]
        public async Task StoreMappingFromEnvelope_StoresAndMigrates_OnlyForUnmappedPnSender()
        {
            var (repo, _, peer) = NewRepo();
            await Establish(repo, peer, PnJid);
            await SetDevices(repo, "27123456789", "0");
            var stanza = Stanza(("id", "M1"), ("from", PnJid), ("sender_lid", LidJid), ("addressing_mode", "pn"));

            await MessageDecryptor.StoreMappingFromEnvelopeAsync(stanza, PnJid, repo, PnJid, null);

            Assert.That(await repo.LidMapping.GetLidForPnAsync(PnJid), Is.EqualTo(LidJid));
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
        }

        [Test]
        public async Task StoreMappingFromEnvelope_Ignores_WhenAlreadyDecryptingAsLid_OrSenderIsLid()
        {
            var (repo, _, _) = NewRepo();
            var stanza = Stanza(("id", "M1"), ("from", PnJid), ("sender_lid", LidJid));

            await MessageDecryptor.StoreMappingFromEnvelopeAsync(stanza, PnJid, repo, LidJid, null);
            await MessageDecryptor.StoreMappingFromEnvelopeAsync(Stanza(("from", LidJid), ("sender_pn", PnJid), ("addressing_mode", "lid")), LidJid, repo, LidJid, null);

            Assert.That(await repo.LidMapping.GetLidForPnAsync(PnJid), Is.Null);
        }
    }
}
