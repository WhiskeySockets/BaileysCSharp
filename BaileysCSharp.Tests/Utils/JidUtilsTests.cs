using BaileysCSharp.Core.Utils;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>JID helpers; behaviour mirrors Baileys WABinary/jid-utils.ts.</summary>
    public class JidUtilsTests
    {
        [Test]
        public void JidDecode_PlainUser()
        {
            var jid = JidUtils.JidDecode("27665245067@s.whatsapp.net")!;
            Assert.That(jid.User, Is.EqualTo("27665245067"));
            Assert.That(jid.Server, Is.EqualTo("s.whatsapp.net"));
            Assert.That(jid.Device, Is.Null);
            Assert.That(jid.DomainType, Is.EqualTo(0));
        }

        [Test]
        public void JidDecode_DeviceJid()
        {
            var jid = JidUtils.JidDecode("27665245067:91@s.whatsapp.net")!;
            Assert.That(jid.User, Is.EqualTo("27665245067"));
            Assert.That(jid.Device, Is.EqualTo(91u));
        }

        [Test]
        public void JidDecode_LidIsDomainType1()
        {
            var jid = JidUtils.JidDecode("123456:7@lid")!;
            Assert.That(jid.User, Is.EqualTo("123456"));
            Assert.That(jid.Server, Is.EqualTo("lid"));
            Assert.That(jid.Device, Is.EqualTo(7u));
            Assert.That(jid.DomainType, Is.EqualTo(1));
        }

        [Test]
        public void JidDecode_GroupAndServerOnly()
        {
            var group = JidUtils.JidDecode("120363264521029662@g.us")!;
            Assert.That((group.User, group.Server), Is.EqualTo(("120363264521029662", "g.us")));

            var serverOnly = JidUtils.JidDecode("@s.whatsapp.net")!;
            Assert.That((serverOnly.User, serverOnly.Server), Is.EqualTo(("", "s.whatsapp.net")));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("no-at-sign")]
        public void JidDecode_Invalid_ReturnsNull(string? input)
        {
            Assert.That(JidUtils.JidDecode(input!), Is.Null);
        }

        [Test]
        public void JidDecode_AgentSuffix()
        {
            Assert.That(JidUtils.JidDecode("1234_1:5@s.whatsapp.net")!.User, Is.EqualTo("1234"));
        }

        [TestCase("123", "s.whatsapp.net", null, null, "123@s.whatsapp.net")]
        [TestCase("123", "s.whatsapp.net", 5u, null, "123:5@s.whatsapp.net")]
        [TestCase("123", "s.whatsapp.net", 0u, null, "123@s.whatsapp.net")]
        [TestCase("123", "lid", 2u, null, "123:2@lid")]
        [TestCase("123", "s.whatsapp.net", null, 1, "123_1@s.whatsapp.net")]
        [TestCase("123", "s.whatsapp.net", 5u, 1, "123_1:5@s.whatsapp.net")]
        [TestCase("", "g.us", null, null, "@g.us")]
        public void JidEncode_Formats(string user, string server, uint? device, int? agent, string expected)
        {
            Assert.That(JidUtils.JidEncode(user, server, device, agent), Is.EqualTo(expected));
        }

        [TestCase("123:5@s.whatsapp.net", "123@s.whatsapp.net")]
        [TestCase("123@s.whatsapp.net", "123@s.whatsapp.net")]
        [TestCase("123:5@lid", "123@lid")]
        [TestCase("120363264521029662@g.us", "120363264521029662@g.us")]
        [TestCase("garbage", "")]
        [TestCase("", "")]
        public void JidNormalizedUser_StripsDevice(string input, string expected)
        {
            Assert.That(JidUtils.JidNormalizedUser(input), Is.EqualTo(expected));
        }

        [Test]
        public void JidNormalizedUser_LegacyCUs()
        {
            Assert.That(JidUtils.JidNormalizedUser("123@c.us"), Is.EqualTo("123@s.whatsapp.net"));
        }

        [TestCase("1@s.whatsapp.net", 0)]
        [TestCase("1@lid", 1)]
        [TestCase("1:99@hosted", 128)]
        [TestCase("1:99@hosted.lid", 129)]
        [TestCase("1_5:2@s.whatsapp.net", 5)]
        public void JidDecode_DomainType(string jid, int expected)
        {
            Assert.That(JidUtils.JidDecode(jid)!.DomainType, Is.EqualTo(expected));
        }

        [Test]
        public void HostedAndPnPredicates()
        {
            Assert.That(JidUtils.IsPnUser("1@s.whatsapp.net"), Is.True);
            Assert.That(JidUtils.IsPnUser("1@lid"), Is.False);
            Assert.That(JidUtils.IsPnUser(null), Is.False);
            Assert.That(JidUtils.IsHostedPnUser("1:99@hosted"), Is.True);
            Assert.That(JidUtils.IsHostedPnUser("1:99@hosted.lid"), Is.False);
            Assert.That(JidUtils.IsHostedLidUser("1:99@hosted.lid"), Is.True);
            Assert.That(JidUtils.IsHostedLidUser("1@lid"), Is.False);
        }

        [Test]
        public void TransferDevice_CopiesTheDeviceOntoTheTargetUser()
        {
            Assert.That(JidUtils.TransferDevice("27123:7@s.whatsapp.net", "9001@lid"), Is.EqualTo("9001:7@lid"));
            Assert.That(JidUtils.TransferDevice("27123@s.whatsapp.net", "9001:3@lid"), Is.EqualTo("9001@lid"));
        }

        [Test]
        public void AreJidsSameUser_IgnoresDeviceAndServer()
        {
            Assert.That(JidUtils.AreJidsSameUser("123:5@s.whatsapp.net", "123@s.whatsapp.net"), Is.True);
            Assert.That(JidUtils.AreJidsSameUser("123@s.whatsapp.net", "124@s.whatsapp.net"), Is.False);
            Assert.That(JidUtils.AreJidsSameUser("123@s.whatsapp.net", null), Is.False);
        }

        [Test]
        public void Predicates()
        {
            Assert.That(JidUtils.IsJidUser("123@s.whatsapp.net"), Is.True);
            Assert.That(JidUtils.IsJidUser("123@g.us"), Is.False);
            Assert.That(JidUtils.IsLidUser("123@lid"), Is.True);
            Assert.That(JidUtils.IsLidUser("123@s.whatsapp.net"), Is.False);
            Assert.That(JidUtils.IsJidGroup("120363@g.us"), Is.True);
            Assert.That(JidUtils.IsJidGroup("123@s.whatsapp.net"), Is.False);
            Assert.That(JidUtils.IsBroadcast("123@broadcast"), Is.True);
            Assert.That(JidUtils.IsJidStatusBroadcast("status@broadcast"), Is.True);
            Assert.That(JidUtils.IsJidStatusBroadcast("123@broadcast"), Is.False);
            Assert.That(JidUtils.IsJidNewsletter("123@newsletter"), Is.True);
            Assert.That(JidUtils.IsJidNewsletter("123@g.us"), Is.False);
        }

        [TestCase("120363264521029662@g.us", "27665245067:91@s.whatsapp.net", "120363264521029662@g.us::27665245067::91")]
        [TestCase("120363264521029662@g.us", "27111111111@s.whatsapp.net", "120363264521029662@g.us::27111111111::0")]
        public void JidToSignalSenderKeyName(string group, string user, string expected)
        {
            Assert.That(JidUtils.JidToSignalSenderKeyName(group, user), Is.EqualTo(expected));
        }
    }
}
