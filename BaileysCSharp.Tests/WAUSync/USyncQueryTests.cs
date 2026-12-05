using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAUSync;
using BaileysCSharp.Core.WAUSync.Protocols;
using BaileysCSharp.Core.Exceptions;
using System.Text;

namespace BaileysCSharp.Tests.WAUSync
{
    /// <summary>Baileys USyncQuery / protocols: node building (socket.ts executeUSyncQuery shapes) and result parsing.</summary>
    public class USyncQueryTests
    {
        private static BinaryNode N(string tag, Dictionary<string, string>? attrs = null, object? content = null)
        {
            var n = new BinaryNode(tag);
            if (attrs != null) foreach (var kv in attrs) n.attrs[kv.Key] = kv.Value;
            if (content != null) n.content = content;
            return n;
        }

        private static BinaryNode Result(params BinaryNode[] users)
            => N("iq", new() { ["type"] = "result" }, new[] { N("usync", null, new[] { N("list", null, users) }) });

        private static BinaryNode Usync(BinaryNode iq) => ((BinaryNode[])iq.content)[0];
        private static BinaryNode Query(BinaryNode iq) => ((BinaryNode[])Usync(iq).content)[0];
        private static BinaryNode List(BinaryNode iq) => ((BinaryNode[])Usync(iq).content)[1];

        [Test]
        public void BuildIq_Envelope_MatchesExecuteUSyncQuery()
        {
            var q = new USyncQuery().WithContext("background").WithMode("delta").WithStatusProtocol().WithUser(new USyncUser().WithId("1@s.whatsapp.net"));
            var iq = q.BuildIq("tag-1");

            Assert.That(iq.tag, Is.EqualTo("iq"));
            Assert.That(iq.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = "s.whatsapp.net", ["type"] = "get", ["xmlns"] = "usync" }));
            Assert.That(Usync(iq).attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["context"] = "background", ["mode"] = "delta", ["sid"] = "tag-1", ["last"] = "true", ["index"] = "0"
            }));
            Assert.That(Query(iq).tag, Is.EqualTo("query"));
            Assert.That(List(iq).tag, Is.EqualTo("list"));
        }

        [Test]
        public void BuildIq_DefaultsToInteractiveQueryMode()
        {
            var iq = new USyncQuery().WithContactProtocol().BuildIq("s");
            Assert.That(Usync(iq).attrs["context"], Is.EqualTo("interactive"));
            Assert.That(Usync(iq).attrs["mode"], Is.EqualTo("query"));
        }

        [Test]
        public void BuildIq_WithoutProtocol_Throws()
        {
            Assert.Throws<Boom>(() => new USyncQuery().WithUser(new USyncUser().WithId("1@s.whatsapp.net")).BuildIq("s"));
        }

        [Test]
        public void BuildIq_QueryElements_PerProtocol()
        {
            var q = new USyncQuery().WithDeviceProtocol().WithContactProtocol().WithStatusProtocol().WithDisappearingModeProtocol()
                .WithLidProtocol().WithUsernameProtocol().WithBotProfileProtocol();
            var children = (BinaryNode[])Query(q.BuildIq("s")).content;

            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "devices", "contact", "status", "disappearing_mode", "lid", "username", "bot" }));
            Assert.That(children[0].attrs["version"], Is.EqualTo("2"));
            var bot = (BinaryNode[])children[6].content;
            Assert.That(bot[0].tag, Is.EqualTo("profile"));
            Assert.That(bot[0].attrs["v"], Is.EqualTo("1"));
        }

        [Test]
        public void BuildIq_UserNode_UsesJidUnlessPhone()
        {
            var q = new USyncQuery().WithContactProtocol()
                .WithUser(new USyncUser().WithId("27123@s.whatsapp.net"))
                .WithUser(new USyncUser().WithPhone("+27123"));
            var users = (BinaryNode[])List(q.BuildIq("s")).content;

            Assert.That(users[0].attrs["jid"], Is.EqualTo("27123@s.whatsapp.net"));
            Assert.That(users[1].attrs.ContainsKey("jid"), Is.False);
            var phoneContact = ((BinaryNode[])users[1].content)[0];
            Assert.That(phoneContact.tag, Is.EqualTo("contact"));
            Assert.That(phoneContact.content, Is.EqualTo("+27123"));
        }

        [Test]
        public void ContactProtocol_UserElement_Variants()
        {
            var p = new USyncContactProtocol();
            Assert.That(p.GetUserElement(new USyncUser().WithPhone("+1"))!.content, Is.EqualTo("+1"));

            var byName = p.GetUserElement(new USyncUser().WithUsername("bob").WithUsernameKey("1234").WithLid("9@lid"))!;
            Assert.That(byName.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["username"] = "bob", ["pin"] = "1234", ["lid"] = "9@lid" }));

            Assert.That(p.GetUserElement(new USyncUser().WithType("business"))!.attrs["type"], Is.EqualTo("business"));
            Assert.That(p.GetUserElement(new USyncUser().WithId("1@s.whatsapp.net"))!.attrs, Is.Empty);
        }

        [Test]
        public void LidProtocol_UserElement_OnlyWithLid()
        {
            var p = new USyncLidProtocol();
            Assert.That(p.GetUserElement(new USyncUser().WithId("1@s.whatsapp.net")), Is.Null);
            Assert.That(p.GetUserElement(new USyncUser().WithLid("9@lid"))!.attrs["jid"], Is.EqualTo("9@lid"));
        }

        [Test]
        public void DeviceProtocol_HasNoUserElement()
        {
            Assert.That(new USyncDeviceProtocol().GetUserElement(new USyncUser().WithId("1@s.whatsapp.net")), Is.Null);
        }

        [Test]
        public void BotProfileProtocol_UserElement_CarriesPersona()
        {
            var node = new USyncBotProfileProtocol().GetUserElement(new USyncUser().WithPersonaId("p1"))!;
            Assert.That(((BinaryNode[])node.content)[0].attrs["persona_id"], Is.EqualTo("p1"));
        }

        [Test]
        public void Parse_NonResult_ReturnsNull()
        {
            var q = new USyncQuery().WithContactProtocol();
            Assert.That(q.ParseResult(N("iq", new() { ["type"] = "error" })), Is.Null);
            Assert.That(q.ParseResult(null), Is.Null);
        }

        [Test]
        public void Parse_Contact()
        {
            var q = new USyncQuery().WithContactProtocol();
            var result = q.ParseResult(Result(
                N("user", new() { ["jid"] = "1@s.whatsapp.net" }, new[] { N("contact", new() { ["type"] = "in" }) }),
                N("user", new() { ["jid"] = "2@s.whatsapp.net" }, new[] { N("contact", new() { ["type"] = "out" }) })))!;

            Assert.That(result.List.Select(x => (x.Id, x.Contact)), Is.EqualTo(new (string, bool?)[] { ("1@s.whatsapp.net", true), ("2@s.whatsapp.net", false) }));
        }

        [Test]
        public void Parse_Devices_WithKeyIndexAndHosted()
        {
            var q = new USyncQuery().WithDeviceProtocol();
            var devices = N("devices", null, new[]
            {
                N("device-list", null, new[]
                {
                    N("device", new() { ["id"] = "0" }),
                    N("device", new() { ["id"] = "7", ["key-index"] = "3" }),
                    N("device", new() { ["id"] = "99", ["key-index"] = "1", ["is_hosted"] = "true" })
                }),
                N("key-index-list", new() { ["ts"] = "1700000000", ["expected_ts"] = "1700000100" }, new byte[] { 1, 2, 3 })
            });
            var result = q.ParseResult(Result(N("user", new() { ["jid"] = "1@s.whatsapp.net" }, new[] { devices })))!;

            var info = result.List[0].Devices!;
            Assert.That(info.DeviceList, Is.EqualTo(new[]
            {
                new DeviceListData(0, 0, false), new DeviceListData(7, 3, false), new DeviceListData(99, 1, true)
            }));
            Assert.That(info.KeyIndex!.Timestamp, Is.EqualTo(1700000000));
            Assert.That(info.KeyIndex.ExpectedTimestamp, Is.EqualTo(1700000100));
            Assert.That(info.KeyIndex.SignedKeyIndex, Is.EqualTo(new byte[] { 1, 2, 3 }));
        }

        [Test]
        public void Parse_Status()
        {
            var q = new USyncQuery().WithStatusProtocol();
            var result = q.ParseResult(Result(
                N("user", new() { ["jid"] = "1@s.whatsapp.net" }, new[] { N("status", new() { ["t"] = "1700000000" }, Encoding.UTF8.GetBytes("hello")) }),
                N("user", new() { ["jid"] = "2@s.whatsapp.net" }, new[] { N("status", new() { ["t"] = "0", ["code"] = "401" }) }),
                N("user", new() { ["jid"] = "3@s.whatsapp.net" }, new[] { N("status", new() { ["t"] = "0" }) })))!;

            Assert.That(result.List[0].Status!.Status, Is.EqualTo("hello"));
            Assert.That(result.List[0].Status!.SetAt, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1700000000)));
            Assert.That(result.List[1].Status!.Status, Is.EqualTo(""), "401 means the status is hidden");
            Assert.That(result.List[2].Status!.Status, Is.Null);
        }

        [Test]
        public void Parse_DisappearingMode()
        {
            var q = new USyncQuery().WithDisappearingModeProtocol();
            var result = q.ParseResult(Result(N("user", new() { ["jid"] = "1@s.whatsapp.net" },
                new[] { N("disappearing_mode", new() { ["duration"] = "604800", ["t"] = "1700000000" }) })))!;

            Assert.That(result.List[0].DisappearingMode, Is.EqualTo(new DisappearingModeData(604800, DateTimeOffset.FromUnixTimeSeconds(1700000000))));
        }

        [Test]
        public void Parse_Lid_AndUsername()
        {
            var q = new USyncQuery().WithLidProtocol().WithUsernameProtocol();
            var result = q.ParseResult(Result(N("user", new() { ["jid"] = "1@s.whatsapp.net" }, new[]
            {
                N("lid", new() { ["val"] = "99@lid" }),
                N("username", null, "bob")
            })))!;

            Assert.That(result.List[0].Lid, Is.EqualTo("99@lid"));
            Assert.That(result.List[0].Username, Is.EqualTo("bob"));
        }

        [Test]
        public void Parse_BotProfile()
        {
            var profile = N("profile", new() { ["persona_id"] = "p1" }, new[]
            {
                N("name", null, "Bot"), N("description", null, "d"),
                N("default"),
                N("commands", null, new[] { N("description", null, "cmds"), N("command", null, new[] { N("name", null, "/a"), N("description", null, "does a") }) }),
                N("prompts", null, new[] { N("prompt", null, new[] { N("emoji", null, "x"), N("text", null, "hi") }) })
            });
            var q = new USyncQuery().WithBotProfileProtocol();
            var result = q.ParseResult(Result(N("user", new() { ["jid"] = "1@bot" }, new[] { N("bot", null, new[] { profile }) })))!;

            var bot = result.List[0].Bot!;
            Assert.That(bot.Name, Is.EqualTo("Bot"));
            Assert.That(bot.PersonaId, Is.EqualTo("p1"));
            Assert.That(bot.IsDefault, Is.True);
            Assert.That(bot.Commands, Is.EqualTo(new[] { new BotProfileCommand("/a", "does a") }));
            Assert.That(bot.Prompts, Is.EqualTo(new[] { "x hi" }));
        }

        [Test]
        public void Parse_ProtocolErrorNode_Throws()
        {
            var q = new USyncQuery().WithContactProtocol();
            var result = Result(N("user", new() { ["jid"] = "1@s.whatsapp.net" },
                new[] { N("contact", new() { ["type"] = "in" }, new[] { N("error", new() { ["code"] = "400", ["text"] = "bad-request" }) }) }));
            Assert.Throws<Boom>(() => q.ParseResult(result));
        }

        [Test]
        public void Parse_UsersWithoutJid_AndUnknownChildren_AreIgnored()
        {
            var q = new USyncQuery().WithContactProtocol();
            var result = q.ParseResult(Result(
                N("user", null, new[] { N("contact", new() { ["type"] = "in" }) }),
                N("user", new() { ["jid"] = "1@s.whatsapp.net" }, new[] { N("something-else") })))!;

            Assert.That(result.List, Has.Count.EqualTo(1));
            Assert.That(result.List[0].Contact, Is.Null);
        }

        [Test]
        public void ExtractDeviceJids_FiltersLikeBaileys()
        {
            var q = new USyncQuery().WithDeviceProtocol();
            BinaryNode User(string jid, params BinaryNode[] devices)
                => N("user", new() { ["jid"] = jid }, new[] { N("devices", null, new[] { N("device-list", null, devices) }) });

            var result = q.ParseResult(Result(
                User("27111@s.whatsapp.net", N("device", new() { ["id"] = "0" }), N("device", new() { ["id"] = "4", ["key-index"] = "1" }), N("device", new() { ["id"] = "5" })),
                User("27999@s.whatsapp.net", N("device", new() { ["id"] = "0" }), N("device", new() { ["id"] = "2", ["key-index"] = "1" }), N("device", new() { ["id"] = "99", ["is_hosted"] = "true", ["key-index"] = "1" }))))!;

            var all = BaileysCSharp.Core.Utils.SignalUtils.ExtractDeviceJids(result.List, "27999:2@s.whatsapp.net", "5555@lid", false);
            Assert.That(all.Select(d => $"{d.User}:{d.Device}"), Is.EqualTo(new[] { "27111:0", "27111:4", "27999:0" }), "no device without key-index, not our own device, no hosted");

            var noZero = BaileysCSharp.Core.Utils.SignalUtils.ExtractDeviceJids(result.List, "27999:2@s.whatsapp.net", "5555@lid", true);
            Assert.That(noZero.Select(d => $"{d.User}:{d.Device}"), Is.EqualTo(new[] { "27111:4" }));
        }

        [Test]
        public void ExtractDeviceJids_CarriesTheServerOfTheQueriedId()
        {
            var q = new USyncQuery().WithDeviceProtocol();
            var result = q.ParseResult(Result(
                N("user", new() { ["jid"] = "150641817182376@lid" }, new[] { N("devices", null, new[] { N("device-list", null, new[] { N("device", new() { ["id"] = "0" }), N("device", new() { ["id"] = "3", ["key-index"] = "1" }) }) }) }),
                N("user", new() { ["jid"] = "27111@s.whatsapp.net" }, new[] { N("devices", null, new[] { N("device-list", null, new[] { N("device", new() { ["id"] = "0" }) }) }) })))!;

            var all = BaileysCSharp.Core.Utils.SignalUtils.ExtractDeviceJids(result.List, "27999:2@s.whatsapp.net", "5555@lid", false);

            Assert.That(all.Select(d => $"{d.User}:{d.Device}@{d.Server}"), Is.EqualTo(new[] { "150641817182376:0@lid", "150641817182376:3@lid", "27111:0@s.whatsapp.net" }));
        }
    }
}
