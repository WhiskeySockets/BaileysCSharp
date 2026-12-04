using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using Microsoft.Extensions.Time.Testing;
using Proto;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Baileys MessageRetryManager: recent-message LRU + TTL, retry counters, session recreation, base keys, phone requests.</summary>
    public class MessageRetryManagerTests
    {
        private static (MessageRetryManager manager, FakeTimeProvider time) Make(int maxRetries = 5, int recentSize = MessageRetryManager.RecentMessagesSize)
        {
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            return (new MessageRetryManager(new DefaultLogger { Level = LogLevel.Fatal }, maxRetries, time, recentSize), time);
        }

        private static Message Text(string text) => new() { Conversation = text };

        #region recent messages

        [Test]
        public void RecentMessage_RoundTrips_PerChatAndId()
        {
            var (m, _) = Make();
            m.AddRecentMessage("a@s.whatsapp.net", "1", Text("hello"));

            Assert.That(m.GetRecentMessage("a@s.whatsapp.net", "1")!.Message.Conversation, Is.EqualTo("hello"));
            Assert.That(m.GetRecentMessage("b@s.whatsapp.net", "1"), Is.Null);
            Assert.That(m.GetRecentMessage("a@s.whatsapp.net", "2"), Is.Null);
        }

        [Test]
        public void RecentMessages_AreBounded_LeastRecentlyUsedIsEvicted()
        {
            var (m, _) = Make(recentSize: 3);
            m.AddRecentMessage("j", "1", Text("1"));
            m.AddRecentMessage("j", "2", Text("2"));
            m.AddRecentMessage("j", "3", Text("3"));
            Assert.That(m.GetRecentMessage("j", "1"), Is.Not.Null);   // touch 1: now 2 is the least recently used

            m.AddRecentMessage("j", "4", Text("4"));

            Assert.That(m.RecentMessageCount, Is.EqualTo(3));
            Assert.That(m.GetRecentMessage("j", "2"), Is.Null);
            Assert.That(m.GetRecentMessage("j", "1"), Is.Not.Null);
            Assert.That(m.GetRecentMessage("j", "3"), Is.Not.Null);
            Assert.That(m.GetRecentMessage("j", "4"), Is.Not.Null);
        }

        [Test]
        public void DefaultSize_Is512()
        {
            var (m, _) = Make();
            for (var i = 0; i < 600; i++) m.AddRecentMessage("j", i.ToString(), Text("x"));
            Assert.That(m.RecentMessageCount, Is.EqualTo(512));
            Assert.That(m.GetRecentMessage("j", "0"), Is.Null);
            Assert.That(m.GetRecentMessage("j", "599"), Is.Not.Null);
        }

        [Test]
        public void RecentMessages_ExpireAfterFiveMinutes()
        {
            var (m, time) = Make();
            m.AddRecentMessage("j", "1", Text("1"));

            time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
            Assert.That(m.GetRecentMessage("j", "1"), Is.Not.Null);

            time.Advance(TimeSpan.FromSeconds(2));
            Assert.That(m.GetRecentMessage("j", "1"), Is.Null);
            Assert.That(m.RecentMessageCount, Is.EqualTo(0));
        }

        [Test]
        public void ReadingARecentMessage_DoesNotExtendItsTtl()
        {
            var (m, time) = Make();
            m.AddRecentMessage("j", "1", Text("1"));
            time.Advance(TimeSpan.FromMinutes(4));
            Assert.That(m.GetRecentMessage("j", "1"), Is.Not.Null);
            time.Advance(TimeSpan.FromMinutes(2));
            Assert.That(m.GetRecentMessage("j", "1"), Is.Null);
        }

        #endregion

        #region retry counters

        [Test]
        public void RetryCounter_IncrementsPerMessage_AndExceedsAtMax()
        {
            var (m, _) = Make(maxRetries: 3);
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(0));
            Assert.That(m.HasExceededMaxRetries("a"), Is.False);

            Assert.That(m.IncrementRetryCount("a"), Is.EqualTo(1));
            Assert.That(m.IncrementRetryCount("a"), Is.EqualTo(2));
            Assert.That(m.IncrementRetryCount("b"), Is.EqualTo(1));
            Assert.That(m.HasExceededMaxRetries("a"), Is.False);

            Assert.That(m.IncrementRetryCount("a"), Is.EqualTo(3));
            Assert.That(m.HasExceededMaxRetries("a"), Is.True);
            Assert.That(m.HasExceededMaxRetries("b"), Is.False);
            Assert.That(m.Statistics.TotalRetries, Is.EqualTo(4));
        }

        [Test]
        public void MaxRetries_CanBeChangedAtRuntime()
        {
            var (m, _) = Make(maxRetries: 5);
            for (var i = 0; i < 2; i++) m.IncrementRetryCount("a");
            m.MaxMsgRetryCount = 2;
            Assert.That(m.HasExceededMaxRetries("a"), Is.True);
        }

        [Test]
        public void RetryCounter_ExpiresAfterFifteenMinutes_ButReadingRefreshesIt()
        {
            var (m, time) = Make();
            m.IncrementRetryCount("a");

            time.Advance(TimeSpan.FromMinutes(14));
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(1));      // sliding: refreshed here
            time.Advance(TimeSpan.FromMinutes(14));
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(1));
            time.Advance(TimeSpan.FromMinutes(16));
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(0));
        }

        [Test]
        public void MarkRetrySuccessAndFailed_ClearCounterRecentMessageAndPhoneRequest()
        {
            var (m, _) = Make();
            foreach (var id in new[] { "ok", "bad" })
            {
                m.IncrementRetryCount(id);
                m.AddRecentMessage("j", id, Text(id));
                m.SchedulePhoneRequest(id, () => Task.CompletedTask);
            }

            m.MarkRetrySuccess("ok");
            m.MarkRetryFailed("bad");

            foreach (var id in new[] { "ok", "bad" })
            {
                Assert.That(m.GetRetryCount(id), Is.EqualTo(0));
                Assert.That(m.GetRecentMessage("j", id), Is.Null);
                Assert.That(m.HasPendingPhoneRequest(id), Is.False);
            }
            Assert.That(m.Statistics.SuccessfulRetries, Is.EqualTo(1));
            Assert.That(m.Statistics.FailedRetries, Is.EqualTo(1));
        }

        [Test]
        public void ResendCounters_AreKeyedByMessageAndParticipant_AndLimitedToMax()
        {
            var (m, _) = Make(maxRetries: 2);
            Assert.That(m.WillSendMessageAgain("1", "p@s.whatsapp.net"), Is.True);
            m.UpdateSendMessageAgainCount("1", "p@s.whatsapp.net");
            Assert.That(m.WillSendMessageAgain("1", "p@s.whatsapp.net"), Is.True);
            m.UpdateSendMessageAgainCount("1", "p@s.whatsapp.net");
            Assert.That(m.WillSendMessageAgain("1", "p@s.whatsapp.net"), Is.False);

            Assert.That(m.WillSendMessageAgain("1", "q@s.whatsapp.net"), Is.True);
            Assert.That(m.WillSendMessageAgain("2", "p@s.whatsapp.net"), Is.True);
        }

        #endregion

        #region session recreation

        [Test]
        public void NoSession_AlwaysRecreates()
        {
            var (m, _) = Make();
            var d1 = m.ShouldRecreateSession("j", hasSession: false);
            var d2 = m.ShouldRecreateSession("j", hasSession: false);
            Assert.That(d1.Recreate, Is.True);
            Assert.That(d2.Recreate, Is.True);
            Assert.That(d1.Reason, Does.Contain("don't have a Signal session"));
        }

        [TestCase(RetryReason.SignalErrorInvalidMessage)]
        [TestCase(RetryReason.SignalErrorBadMac)]
        public void MacErrors_RecreateImmediately_EvenRightAfterARecreation(RetryReason reason)
        {
            var (m, _) = Make();
            Assert.That(m.ShouldRecreateSession("j", true).Recreate, Is.True);     // first: no history
            Assert.That(m.ShouldRecreateSession("j", true).Recreate, Is.False);    // within the hour: no
            var mac = m.ShouldRecreateSession("j", true, reason);
            Assert.That(mac.Recreate, Is.True);
            Assert.That(mac.Reason, Does.Contain("MAC error"));
        }

        [Test]
        public void NonMacErrors_DoNotForceRecreation()
        {
            var (m, _) = Make();
            m.ShouldRecreateSession("j", true);
            Assert.That(m.ShouldRecreateSession("j", true, RetryReason.SignalErrorNoSession).Recreate, Is.False);
            Assert.That(m.ShouldRecreateSession("j", true, RetryReason.UnknownError).Recreate, Is.False);
        }

        [Test]
        public void Recreation_IsRateLimitedToOncePerHourPerJid()
        {
            var (m, time) = Make();
            Assert.That(m.ShouldRecreateSession("j", true).Recreate, Is.True);
            Assert.That(m.ShouldRecreateSession("other", true).Recreate, Is.True);

            time.Advance(TimeSpan.FromMinutes(59));
            Assert.That(m.ShouldRecreateSession("j", true).Recreate, Is.False);

            time.Advance(TimeSpan.FromMinutes(2));
            Assert.That(m.ShouldRecreateSession("j", true).Recreate, Is.True);
            Assert.That(m.Statistics.SessionRecreations, Is.EqualTo(3));
        }

        [Test]
        public void ParseRetryErrorCode_FollowsBaileys()
        {
            Assert.That(MessageRetryManager.ParseRetryErrorCode(null), Is.Null);
            Assert.That(MessageRetryManager.ParseRetryErrorCode(""), Is.Null);
            Assert.That(MessageRetryManager.ParseRetryErrorCode("abc"), Is.Null);
            Assert.That(MessageRetryManager.ParseRetryErrorCode("0"), Is.EqualTo(RetryReason.UnknownError));
            Assert.That(MessageRetryManager.ParseRetryErrorCode("4"), Is.EqualTo(RetryReason.SignalErrorInvalidMessage));
            Assert.That(MessageRetryManager.ParseRetryErrorCode("7"), Is.EqualTo(RetryReason.SignalErrorBadMac));
            Assert.That(MessageRetryManager.ParseRetryErrorCode("13"), Is.EqualTo(RetryReason.StatusRevokeDelay));
            Assert.That(MessageRetryManager.ParseRetryErrorCode("99"), Is.EqualTo(RetryReason.UnknownError));
            Assert.That(MessageRetryManager.IsMacError(RetryReason.SignalErrorBadMac), Is.True);
            Assert.That(MessageRetryManager.IsMacError(RetryReason.SignalErrorNoSession), Is.False);
            Assert.That(MessageRetryManager.IsMacError(null), Is.False);
        }

        [Test]
        public void RetryReasonCodes_MatchWhatsAppWeb()
        {
            Assert.That((int)RetryReason.SignalErrorInvalidMessage, Is.EqualTo(4));
            Assert.That((int)RetryReason.SignalErrorBadMac, Is.EqualTo(7));
            Assert.That((int)RetryReason.StatusRevokeDelay, Is.EqualTo(13));
        }

        #endregion

        #region base keys

        [Test]
        public void BaseKey_Dedupe_DetectsSameKeyOnly()
        {
            var (m, _) = Make();
            byte[] key = [1, 2, 3, 4];
            Assert.That(m.HasSameBaseKey("addr", "1", key), Is.False);

            m.SaveBaseKey("addr", "1", key);
            Assert.That(m.HasSameBaseKey("addr", "1", [1, 2, 3, 4]), Is.True);
            Assert.That(m.HasSameBaseKey("addr", "1", [1, 2, 3, 5]), Is.False);
            Assert.That(m.HasSameBaseKey("addr", "1", [1, 2, 3]), Is.False);
            Assert.That(m.HasSameBaseKey("addr", "2", key), Is.False);
            Assert.That(m.HasSameBaseKey("other", "1", key), Is.False);

            m.DeleteBaseKey("addr", "1");
            Assert.That(m.HasSameBaseKey("addr", "1", key), Is.False);
        }

        [Test]
        public void BaseKey_Expires()
        {
            var (m, time) = Make();
            m.SaveBaseKey("addr", "1", [9]);
            time.Advance(TimeSpan.FromMinutes(16));
            Assert.That(m.HasSameBaseKey("addr", "1", [9]), Is.False);
        }

        #endregion

        #region phone requests

        [Test]
        public void PhoneRequest_FiresAfterTheDelay_Once()
        {
            var (m, time) = Make();
            var calls = 0;
            m.SchedulePhoneRequest("1", () => { calls++; return Task.CompletedTask; });
            Assert.That(m.HasPendingPhoneRequest("1"), Is.True);

            time.Advance(TimeSpan.FromMilliseconds(2999));
            Assert.That(calls, Is.EqualTo(0));
            time.Advance(TimeSpan.FromMilliseconds(2));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(m.HasPendingPhoneRequest("1"), Is.False);
            time.Advance(TimeSpan.FromMinutes(1));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(m.Statistics.PhoneRequests, Is.EqualTo(1));
        }

        [Test]
        public void PhoneRequest_CanBeCancelled_AndRescheduleReplacesThePendingOne()
        {
            var (m, time) = Make();
            var calls = new List<string>();
            m.SchedulePhoneRequest("1", () => { calls.Add("first"); return Task.CompletedTask; });
            m.SchedulePhoneRequest("1", () => { calls.Add("second"); return Task.CompletedTask; });
            m.SchedulePhoneRequest("2", () => { calls.Add("cancelled"); return Task.CompletedTask; });
            m.CancelPendingPhoneRequest("2");

            time.Advance(TimeSpan.FromSeconds(10));
            Assert.That(calls, Is.EqualTo(new[] { "second" }));
        }

        [Test]
        public void PhoneRequest_FailingCallback_IsContained()
        {
            var (m, time) = Make();
            m.SchedulePhoneRequest("1", () => throw new InvalidOperationException("nope"));
            Assert.DoesNotThrow(() => time.Advance(TimeSpan.FromSeconds(10)));
        }

        #endregion

        [Test]
        public void Clear_ResetsEverything()
        {
            var (m, time) = Make();
            m.AddRecentMessage("j", "1", Text("1"));
            m.IncrementRetryCount("1");
            m.SaveBaseKey("a", "1", [1]);
            m.UpdateSendMessageAgainCount("1", "p");
            var fired = false;
            m.SchedulePhoneRequest("1", () => { fired = true; return Task.CompletedTask; });

            m.Clear();
            time.Advance(TimeSpan.FromMinutes(1));

            Assert.That(m.RecentMessageCount, Is.EqualTo(0));
            Assert.That(m.GetRetryCount("1"), Is.EqualTo(0));
            Assert.That(m.HasSameBaseKey("a", "1", [1]), Is.False);
            Assert.That(m.WillSendMessageAgain("1", "p"), Is.True);
            Assert.That(fired, Is.False);
            Assert.That(m.Statistics.TotalRetries, Is.EqualTo(0));
        }

        [Test]
        public async Task ConcurrentUse_IsThreadSafe()
        {
            var (m, _) = Make(maxRetries: 100000, recentSize: 64);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                for (var i = 0; i < 2000; i++)
                {
                    var id = (i % 50).ToString();
                    m.AddRecentMessage("j", id + "-" + t, Text("x"));
                    m.IncrementRetryCount(id);
                    m.GetRecentMessage("j", id + "-" + t);
                    m.ShouldRecreateSession("j" + t, true);
                    m.SaveBaseKey("a", id, [1]);
                    m.HasSameBaseKey("a", id, [1]);
                    if (i % 10 == 0) m.MarkRetrySuccess(id);
                }
            })));

            Assert.That(m.RecentMessageCount, Is.LessThanOrEqualTo(64));
        }
    }
}
