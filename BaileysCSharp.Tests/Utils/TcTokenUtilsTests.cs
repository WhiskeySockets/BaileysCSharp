using System.Text;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Auth;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Privacy tokens: storage format, expiry buckets, jid resolution, IQ / notification parsing, attach on send and presence, index and prune.</summary>
    public class TcTokenUtilsTests
    {
        private const string PnJid = "27123456789@s.whatsapp.net";
        private const string LidJid = "150641817182376@lid";
        private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private static FakeTimeProvider Clock() => new(Now);
        private static string Ts(TimeSpan ago) => Now.Subtract(ago).ToUnixTimeSeconds().ToString();

        private static Func<string, Task<string?>> Mapping(string? lid) => _ => Task.FromResult(lid);

        private static BinaryNode Tokens(params (string type, string? t, byte[]? content, string? jid)[] items)
            => new("iq", new BinaryNode("tokens", items.Select(i =>
            {
                var n = new BinaryNode("token");
                n.attrs["type"] = i.type;
                if (i.t != null) n.attrs["t"] = i.t;
                if (i.jid != null) n.attrs["jid"] = i.jid;
                if (i.content != null) n.content = i.content;
                return n;
            }).ToArray()));

        // ------------------------------------------------------------ expiry

        [Test]
        public void Expiry_UsesFourWeeklyBuckets()
        {
            var time = Clock();
            var bucket = 604800L;
            var cutoff = (Now.ToUnixTimeSeconds() / bucket - 3) * bucket;

            Assert.That(TcTokenUtils.IsTcTokenExpired(cutoff.ToString(), time), Is.False);
            Assert.That(TcTokenUtils.IsTcTokenExpired((cutoff - 1).ToString(), time), Is.True);
            Assert.That(TcTokenUtils.IsTcTokenExpired(Now.ToUnixTimeSeconds(), time), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("abc")]
        public void Expiry_MissingOrUnparseable_IsExpired(string? value)
            => Assert.That(TcTokenUtils.IsTcTokenExpired(value, Clock()), Is.True);

        [Test]
        public void ShouldSendNewToken_OncePerBucket()
        {
            var time = Clock();
            var now = Now.ToUnixTimeSeconds();
            Assert.That(TcTokenUtils.ShouldSendNewTcToken(null, time), Is.True);
            Assert.That(TcTokenUtils.ShouldSendNewTcToken(now, time), Is.False);
            Assert.That(TcTokenUtils.ShouldSendNewTcToken(now - 604800, time), Is.True);
        }

        // ------------------------------------------------------------ jid resolution

        [Test]
        public async Task ResolveTcTokenJid_UsesTheLidWhenMapped_ElseThePn()
        {
            Assert.That(await TcTokenUtils.ResolveTcTokenJidAsync(PnJid, Mapping(LidJid)), Is.EqualTo(LidJid));
            Assert.That(await TcTokenUtils.ResolveTcTokenJidAsync(PnJid, Mapping(null)), Is.EqualTo(PnJid));
            Assert.That(await TcTokenUtils.ResolveTcTokenJidAsync(LidJid, _ => throw new InvalidOperationException("no lookup for a lid")), Is.EqualTo(LidJid));
        }

        [Test]
        public async Task ResolveIssuanceJid_FollowsTheAbProp()
        {
            Assert.That(await TcTokenUtils.ResolveIssuanceJidAsync(PnJid, true, Mapping(LidJid)), Is.EqualTo(LidJid), "issue to lid");
            Assert.That(await TcTokenUtils.ResolveIssuanceJidAsync(PnJid, true, Mapping(null)), Is.EqualTo(PnJid), "no mapping, keep pn");
            Assert.That(await TcTokenUtils.ResolveIssuanceJidAsync(LidJid, false, Mapping(null), _ => Task.FromResult<string?>(PnJid)), Is.EqualTo(PnJid), "issue to pn");
            Assert.That(await TcTokenUtils.ResolveIssuanceJidAsync(LidJid, false, Mapping(null), _ => Task.FromResult<string?>(null)), Is.EqualTo(LidJid));
            Assert.That(await TcTokenUtils.ResolveIssuanceJidAsync(PnJid, false, Mapping(LidJid)), Is.EqualTo(PnJid));
        }

        [TestCase(PnJid, true)]
        [TestCase(LidJid, true)]
        [TestCase("27123@c.us", true)]
        [TestCase("0@c.us", false)]
        [TestCase("13135550002@c.us", false)]
        [TestCase("13135550002@s.whatsapp.net", false)]
        [TestCase("13165550012@s.whatsapp.net", false)]
        [TestCase("123@bot", false)]
        [TestCase("123@g.us", false)]
        [TestCase(null, false)]
        public void IsRegularUser(string? jid, bool expected) => Assert.That(TcTokenUtils.IsRegularUser(jid), Is.EqualTo(expected));

        // ------------------------------------------------------------ store from iq / notification

        [Test]
        public async Task Store_WritesTokenAndTimestamp_UnderTheLid()
        {
            var keys = new InMemorySignalKeyStore();
            var stored = new List<string>();
            var result = Tokens(("trusted_contact", "1799999999", [1, 2, 3], "99999@s.whatsapp.net"));

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(result, PnJid, keys, Mapping(LidJid), stored.Add);

            var entry = await keys.GetOneAsync(SignalKeyTypes.TcToken, LidJid);
            Assert.That(entry!.Token, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(entry.Timestamp, Is.EqualTo("1799999999"));
            Assert.That(stored, Is.EqualTo(new[] { LidJid }));
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, PnJid), Is.Null);
        }

        [Test]
        public async Task Store_FallsBackToTheNodesJid_AndKeepsSenderTimestamp()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, PnJid, new TcTokenEntry { Token = [], SenderTimestamp = 77 });

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(Tokens(("trusted_contact", "100", [9], PnJid + "")), null, keys, Mapping(null));

            var entry = await keys.GetOneAsync(SignalKeyTypes.TcToken, PnJid);
            Assert.That(entry!.Token, Is.EqualTo(new byte[] { 9 }));
            Assert.That(entry.SenderTimestamp, Is.EqualTo(77));
        }

        [Test]
        public async Task Store_IgnoresWrongTypeMissingTimestampOlderTokenAndNonUsers()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, PnJid, new TcTokenEntry { Token = [5], Timestamp = "200" });

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(Tokens(
                ("other", "300", [1], null),                 // wrong type
                ("trusted_contact", null, [2], null),        // no timestamp
                ("trusted_contact", "199", [3], null),       // older than stored
                ("trusted_contact", "300", null, null)),     // no byte content
                PnJid, keys, Mapping(null));
            Assert.That((await keys.GetOneAsync(SignalKeyTypes.TcToken, PnJid))!.Token, Is.EqualTo(new byte[] { 5 }));

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(Tokens(("trusted_contact", "300", [1], null)), "0@c.us", keys, Mapping(null));
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, "0@s.whatsapp.net"), Is.Null, "PSA is not a regular user");

            await TcTokenUtils.StoreTcTokensFromIqResultAsync(Tokens(("trusted_contact", "200", [6], null)), PnJid, keys, Mapping(null));
            Assert.That((await keys.GetOneAsync(SignalKeyTypes.TcToken, PnJid))!.Token, Is.EqualTo(new byte[] { 6 }), "same timestamp replaces");
        }

        [Test]
        public async Task Store_NodeWithoutTokensChild_DoesNothing()
        {
            var keys = new InMemorySignalKeyStore();
            await TcTokenUtils.StoreTcTokensFromIqResultAsync(new BinaryNode("iq"), PnJid, keys, Mapping(null));
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, PnJid), Is.Null);
        }

        // ------------------------------------------------------------ build / attach

        [Test]
        public async Task Build_ValidToken_IsAttachedWithItsTimestamp()
        {
            var keys = new InMemorySignalKeyStore();
            var t = Ts(TimeSpan.FromDays(1));
            await keys.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [1, 2], Timestamp = t });

            var nodes = await TcTokenUtils.BuildTcTokenFromJidAsync(keys, PnJid, Mapping(LidJid), time: Clock());

            Assert.That(nodes, Has.Length.EqualTo(1));
            Assert.That(nodes![0].tag, Is.EqualTo("tctoken"));
            Assert.That(nodes[0].attrs["t"], Is.EqualTo(t));
            Assert.That(nodes[0].content, Is.EqualTo(new byte[] { 1, 2 }));
        }

        [Test]
        public async Task Build_NoMapping_UsesThePnKey()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, PnJid, new TcTokenEntry { Token = [1], Timestamp = Ts(TimeSpan.Zero) });
            Assert.That(await TcTokenUtils.BuildTcTokenFromJidAsync(keys, PnJid, Mapping(null), time: Clock()), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task Build_NothingStored_ReturnsNull_OrTheBaseContent()
        {
            var keys = new InMemorySignalKeyStore();
            Assert.That(await TcTokenUtils.BuildTcTokenFromJidAsync(keys, PnJid, Mapping(null), time: Clock()), Is.Null);
            var content = await TcTokenUtils.BuildTcTokenFromJidAsync(keys, PnJid, Mapping(null), [new BinaryNode("x")], Clock());
            Assert.That(content!.Select(n => n.tag), Is.EqualTo(new[] { "x" }));
        }

        [Test]
        public async Task Build_ExpiredToken_IsCleared_KeepingSenderTimestamp()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [1], Timestamp = Ts(TimeSpan.FromDays(60)), SenderTimestamp = 42 });

            Assert.That(await TcTokenUtils.BuildTcTokenFromJidAsync(keys, PnJid, Mapping(LidJid), time: Clock()), Is.Null);

            var after = await keys.GetOneAsync(SignalKeyTypes.TcToken, LidJid);
            Assert.That(after!.Token, Is.Empty);
            Assert.That(after.SenderTimestamp, Is.EqualTo(42));
        }

        [Test]
        public async Task Build_ExpiredToken_WithoutSenderTimestamp_IsDeleted()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [1], Timestamp = Ts(TimeSpan.FromDays(60)) });
            await TcTokenUtils.BuildTcTokenFromJidAsync(keys, LidJid, Mapping(null), time: Clock());
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, LidJid), Is.Null);
        }

        [Test]
        public async Task PrepareSendToken_ResolvesToLid_AndTreatsExpiredAsMissing()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [7], Timestamp = Ts(TimeSpan.FromDays(2)), SenderTimestamp = 5 });

            var ok = await TcTokenUtils.PrepareSendTokenAsync(keys, PnJid, Mapping(LidJid), Clock());
            Assert.That(ok.StorageJid, Is.EqualTo(LidJid));
            Assert.That(ok.Token, Is.EqualTo(new byte[] { 7 }));
            Assert.That(ok.Entry!.SenderTimestamp, Is.EqualTo(5));

            var noMapping = await TcTokenUtils.PrepareSendTokenAsync(keys, PnJid, Mapping(null), Clock());
            Assert.That(noMapping.StorageJid, Is.EqualTo(PnJid), "PN fallback when no LID is known");
            Assert.That(noMapping.Token, Is.Null);

            await keys.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [7], Timestamp = Ts(TimeSpan.FromDays(90)), SenderTimestamp = 5 });
            var expired = await TcTokenUtils.PrepareSendTokenAsync(keys, PnJid, Mapping(LidJid), Clock());
            Assert.That(expired.Token, Is.Null);
            Assert.That(expired.Entry!.SenderTimestamp, Is.EqualTo(5), "the entry is still returned for the issuance dedupe");
            Assert.That((await keys.GetOneAsync(SignalKeyTypes.TcToken, LidJid))!.Token, Is.Empty);
        }

        // ------------------------------------------------------------ persisted shape

        [Test]
        public async Task EntryIsPersistedLikeBaileys_TokenAsBufferAndStringTimestamp()
        {
            var root = Path.Combine(Path.GetTempPath(), "tctoken-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new FileSignalKeyStore(root);
                await store.SetOneAsync(SignalKeyTypes.TcToken, LidJid, new TcTokenEntry { Token = [1, 2], Timestamp = "1799999999", SenderTimestamp = 9 });

                var json = await File.ReadAllTextAsync(Path.Combine(root, "tctoken-150641817182376@lid.json"));
                Assert.That(json, Does.Contain("\"timestamp\":\"1799999999\"").Or.Contain("\"timestamp\": \"1799999999\""));
                Assert.That(json, Does.Contain("Buffer"));
                Assert.That(json, Does.Contain("senderTimestamp"));

                // and a Baileys-written file reads back
                await File.WriteAllTextAsync(Path.Combine(root, "tctoken-5@lid.json"),
                    "{\"token\":{\"type\":\"Buffer\",\"data\":\"AQID\"},\"timestamp\":\"123\"}");
                var read = await store.GetOneAsync(SignalKeyTypes.TcToken, "5@lid");
                Assert.That(read!.Token, Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(read.Timestamp, Is.EqualTo("123"));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // ------------------------------------------------------------ index and prune

        [Test]
        public async Task Index_RoundTrips_AndMergesWithPersisted()
        {
            var keys = new InMemorySignalKeyStore();
            var set = new SignalDataSet();
            await TcTokenUtils.AddMergedIndexAsync(keys, set, ["a@lid", "b@lid", "__index", ""]);
            await keys.SetAsync(set);
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.EqualTo(new[] { "a@lid", "b@lid" }));

            var set2 = new SignalDataSet();
            await TcTokenUtils.AddMergedIndexAsync(keys, set2, ["b@lid", "c@lid"]);
            await keys.SetAsync(set2);
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.EqualTo(new[] { "a@lid", "b@lid", "c@lid" }));

            // stored as Baileys does: the JSON array in the token bytes
            var raw = await keys.GetOneAsync(SignalKeyTypes.TcToken, "__index");
            Assert.That(Encoding.UTF8.GetString(raw!.Token), Is.EqualTo("[\"a@lid\",\"b@lid\",\"c@lid\"]"));
        }

        [Test]
        public async Task Index_CorruptContent_ReadsAsEmpty()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, "__index", new TcTokenEntry { Token = Encoding.UTF8.GetBytes("not json") });
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.Empty);
        }

        [Test]
        public async Task TrackedIds_AreSavedFiveSecondsAfterTheLastNewOne()
        {
            var time = Clock();
            var keys = new InMemorySignalKeyStore();
            using var index = new TcTokenIndex(keys, new RecordingLogger(), time);

            index.Track("a@lid");
            time.Advance(TimeSpan.FromSeconds(4));
            index.Track("b@lid");
            index.Track("b@lid"); // not new, no reschedule
            time.Advance(TimeSpan.FromSeconds(4));
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.Empty, "debounced");

            time.Advance(TimeSpan.FromSeconds(2));
            Assert.That(SpinWait.SpinUntil(() => TcTokenUtils.ReadIndexAsync(keys).GetAwaiter().GetResult().Count == 2, TimeSpan.FromSeconds(5)), Is.True);
        }

        [Test]
        public async Task CancelPendingSave_DropsTheScheduledWrite()
        {
            var time = Clock();
            var keys = new InMemorySignalKeyStore();
            using var index = new TcTokenIndex(keys, null, time);
            index.Track("a@lid");
            index.CancelPendingSave();
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(50);
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.Empty);
        }

        [Test]
        public void Prune_IsThrottledToOncePerDay()
        {
            var time = Clock();
            using var index = new TcTokenIndex(new InMemorySignalKeyStore(), null, time);
            Assert.That(index.TryBeginPrune(), Is.True);
            time.Advance(TimeSpan.FromHours(23));
            Assert.That(index.TryBeginPrune(), Is.False);
            time.Advance(TimeSpan.FromHours(2));
            Assert.That(index.TryBeginPrune(), Is.True);
        }

        [Test]
        public async Task Prune_RemovesExpiredKeepsValid_AndRewritesTheIndex()
        {
            var time = Clock();
            var keys = new InMemorySignalKeyStore();
            var old = Ts(TimeSpan.FromDays(60));
            var fresh = Ts(TimeSpan.FromDays(1));
            var oldSender = Now.AddDays(-60).ToUnixTimeSeconds();
            var freshSender = Now.AddDays(-1).ToUnixTimeSeconds();

            await keys.SetOneAsync(SignalKeyTypes.TcToken, "valid@lid", new TcTokenEntry { Token = [1], Timestamp = fresh });
            await keys.SetOneAsync(SignalKeyTypes.TcToken, "expired@lid", new TcTokenEntry { Token = [1], Timestamp = old });
            await keys.SetOneAsync(SignalKeyTypes.TcToken, "expired-keep-sender@lid", new TcTokenEntry { Token = [1], Timestamp = old, SenderTimestamp = freshSender });
            await keys.SetOneAsync(SignalKeyTypes.TcToken, "both-expired@lid", new TcTokenEntry { Token = [1], Timestamp = old, SenderTimestamp = oldSender });
            var set = new SignalDataSet();
            await TcTokenUtils.AddMergedIndexAsync(keys, set, ["valid@lid", "expired@lid", "expired-keep-sender@lid", "both-expired@lid", "ghost@lid"]);
            await keys.SetAsync(set);

            using var index = new TcTokenIndex(keys, null, time);
            await index.PruneExpiredAsync();

            Assert.That((await keys.GetOneAsync(SignalKeyTypes.TcToken, "valid@lid"))!.Token, Is.EqualTo(new byte[] { 1 }));
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, "expired@lid"), Is.Null);
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, "both-expired@lid"), Is.Null);
            var kept = await keys.GetOneAsync(SignalKeyTypes.TcToken, "expired-keep-sender@lid");
            Assert.That(kept!.Token, Is.Empty);
            Assert.That(kept.SenderTimestamp, Is.EqualTo(freshSender));
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Is.EquivalentTo(new[] { "valid@lid", "expired-keep-sender@lid" }));
        }
    }
}
