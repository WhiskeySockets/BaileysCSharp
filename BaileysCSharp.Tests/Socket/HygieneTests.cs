using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>M0 hygiene fixes: tag counter, app-state sync retry rule, presence subscribe shaping, WA version.</summary>
    public class HygieneTests
    {
        [Test]
        public void DefaultVersion_MatchesBaileys()
        {
            Assert.That(new SocketConfig().Version, Is.EqualTo(new uint[] { 2, 3000, 1056491763 }));
        }

        [Test]
        public void NextMessageTag_FormatAndOrder()
        {
            long counter = 1;
            Assert.That(BaseSocket.NextMessageTag("12.34-", ref counter), Is.EqualTo("12.34-1"));
            Assert.That(BaseSocket.NextMessageTag("12.34-", ref counter), Is.EqualTo("12.34-2"));
            Assert.That(counter, Is.EqualTo(3));
        }

        [Test]
        public void NextMessageTag_UniqueUnderParallelCalls()
        {
            long counter = 1;
            var tags = new ConcurrentBag<string>();
            Parallel.For(0, 10000, _ => tags.Add(BaseSocket.NextMessageTag("p-", ref counter)));
            Assert.That(tags.Distinct().Count(), Is.EqualTo(10000));
        }

        [Test]
        public void AppStateSync_RecoverableBelowMaxAttempts()
        {
            var ex = new Boom("fail", DisconnectReason.None);
            Assert.That(ChatSocket.IsAppStateSyncIrrecoverable(ex, 1), Is.False);
        }

        [Test]
        public void AppStateSync_IrrecoverableAtMaxAttempts()
        {
            var ex = new Boom("fail", DisconnectReason.None);
            Assert.That(ChatSocket.MaxSyncAttempts, Is.EqualTo(2));
            Assert.That(ChatSocket.IsAppStateSyncIrrecoverable(ex, 2), Is.True);
            Assert.That(ChatSocket.IsAppStateSyncIrrecoverable(ex, 3), Is.True);
        }

        [Test]
        public void AppStateSync_MissingKeyIsIrrecoverable()
        {
            var ex = new Boom("no key", DisconnectReason.NoKeyForMutation);
            Assert.That(ChatSocket.IsAppStateSyncIrrecoverable(ex, 1), Is.True);
        }

        [Test]
        public void PresenceSubscribe_NoToken_NoContent()
        {
            Assert.That(ChatSocket.BuildPresenceSubscribeContent(null), Is.Null);
            Assert.That(ChatSocket.BuildPresenceSubscribeContent(Array.Empty<byte>()), Is.Null);
        }

        [Test]
        public void PresenceSubscribe_WithToken_HasTcTokenChild()
        {
            var token = new byte[] { 1, 2, 3 };
            var content = ChatSocket.BuildPresenceSubscribeContent(token)!;
            Assert.That(content, Has.Length.EqualTo(1));
            Assert.That(content[0].tag, Is.EqualTo("tctoken"));
            Assert.That(content[0].content, Is.EqualTo(token));
        }
    }
}
