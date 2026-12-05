using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>M0 hygiene fixes: tag counter, app-state sync retry rule, presence subscribe moved to TcTokenUtilsTests, WA version.</summary>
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

        // presence subscribe attaches the stored tctoken (with its timestamp) only when valid: see TcTokenUtilsTests (Build_*)
    }
}
