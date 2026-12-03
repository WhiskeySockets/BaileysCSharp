using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>Group sender-key layer (SignalRepository / GroupCipher / GroupSessionBuilder).</summary>
    public class GroupCipherTests
    {
        private const string AliceJid = "27111111111@s.whatsapp.net";
        private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);
        private static string Text(byte[] data) => System.Text.Encoding.UTF8.GetString(data);

        private static Message.Types.SenderKeyDistributionMessage Skdm(string group, byte[] serialized) => new()
        {
            GroupId = group,
            AxolotlSenderKeyDistributionMessage = ByteString.CopyFrom(serialized)
        };

        [Test]
        public void Group_SenderKeyRoundTrip_IncludingOutOfOrder()
        {
            var group = "120363000000000001@g.us";
            var aliceRepo = new SignalRepository(Party.Create().Auth);
            var bobRepo = new SignalRepository(Party.Create().Auth);

            var sent = new List<GroupCipherMessage>();
            for (var i = 0; i < 5; i++)
                sent.Add(aliceRepo.EncryptGroupMessage(group, AliceJid, Bytes($"g{i}")));

            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, sent[0].SenderKeyDistributionMessage));

            foreach (var i in new[] { 0, 3, 1 })
                Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, sent[i].CipherText)), Is.EqualTo($"g{i}"));

            // A repeated distribution message must not wipe the keys already stored for skipped messages.
            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, sent[4].SenderKeyDistributionMessage));
            foreach (var i in new[] { 4, 2 })
                Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, sent[i].CipherText)), Is.EqualTo($"g{i}"));

            // Replays are rejected.
            Assert.That(() => { bobRepo.DecryptGroupMessage(group, AliceJid, sent[2].CipherText); }, Throws.TypeOf<GroupCipherException>());
        }

        [Test]
        public void Group_TamperedMessageIsRejected()
        {
            var group = "120363000000000002@g.us";
            var aliceRepo = new SignalRepository(Party.Create().Auth);
            var bobRepo = new SignalRepository(Party.Create().Auth);
            var m = aliceRepo.EncryptGroupMessage(group, AliceJid, Bytes("hi"));
            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, m.SenderKeyDistributionMessage));
            var bad = (byte[])m.CipherText.Clone();
            bad[8] ^= 0x01;
            Assert.That(() => { bobRepo.DecryptGroupMessage(group, AliceJid, bad); }, Throws.TypeOf<GroupCipherException>());
            Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, m.CipherText)), Is.EqualTo("hi"));
        }

        [Test]
        public void Group_CreateUsesFreshRandomKeys()
        {
            // Regression: GroupSessionBuilder.Create used a hard-coded key id, chain seed and signing key.
            var a = new GroupSessionBuilder(Party.Create().Storage).Create("g@g.us::a.0");
            var b = new GroupSessionBuilder(Party.Create().Storage).Create("g@g.us::a.0");
            Assert.That(a.Id, Is.Not.EqualTo(b.Id));
            Assert.That(a.ChainKey, Is.Not.EqualTo(b.ChainKey));
            Assert.That(a.SigningKey, Is.Not.EqualTo(b.SigningKey));
            Assert.That(a.SigningKey.Length, Is.EqualTo(33));
            Assert.That(a.ChainKey.Length, Is.EqualTo(32));

            // And Create is stable for an existing record.
            var party = Party.Create();
            var builder = new GroupSessionBuilder(party.Storage);
            var first = builder.Create("g@g.us::b.0");
            var second = builder.Create("g@g.us::b.0");
            Assert.That(second.Id, Is.EqualTo(first.Id));
            Assert.That(second.SigningKey, Is.EqualTo(first.SigningKey));
        }

        [Test]
        public void Group_EncryptDoesNotSkipIterations()
        {
            var group = "120363000000000003@g.us";
            var party = Party.Create();
            var repo = new SignalRepository(party.Auth);
            for (var i = 0; i < 4; i++)
                repo.EncryptGroupMessage(group, AliceJid, Bytes("x"));
            var record = party.Auth.Keys.Get<SenderKeyRecord>($"{group}::27111111111.0")!;
            var state = record.GetLatestSenderKeyState()!;
            Assert.That(state.SenderChainKey.Iteration, Is.EqualTo(4u));
            Assert.That(state.SenderMessages, Is.Empty);
        }

    }
}
