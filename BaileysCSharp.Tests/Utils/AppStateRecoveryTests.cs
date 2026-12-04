using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Utils
{
    public class AppStateRecoveryTests
    {
        private static Boom MissingKey() => new("no key", DisconnectReason.NoKeyForMutation) { IsMissingKey = true };
        private static Boom Other() => new("bad mac", DisconnectReason.None);

        [Test]
        public void MaxSyncAttempts_IsTwo() => Assert.That(AppStateRecovery.MaxSyncAttempts, Is.EqualTo(2));

        [Test]
        public void IsMissingKeyError_OnlyForFlaggedBooms()
        {
            Assert.That(AppStateRecovery.IsMissingKeyError(MissingKey()), Is.True);
            Assert.That(AppStateRecovery.IsMissingKeyError(Other()), Is.False);
            Assert.That(AppStateRecovery.IsMissingKeyError(new InvalidOperationException()), Is.False);
            Assert.That(AppStateRecovery.IsMissingKeyError(null), Is.False);
        }

        [TestCase(1, false)]
        [TestCase(2, true)]
        [TestCase(3, true)]
        public void IsIrrecoverable_AtMaxAttempts(int attempts, bool expected)
            => Assert.That(AppStateRecovery.IsAppStateSyncIrrecoverable(Other(), attempts), Is.EqualTo(expected));

        [Test]
        public void MissingKey_IsNotIrrecoverableByItself()
            => Assert.That(AppStateRecovery.IsAppStateSyncIrrecoverable(MissingKey(), 1), Is.False);

        [Test]
        public void Classify_FirstFailureForcesSnapshot_SecondGivesUp()
        {
            Assert.That(AppStateRecovery.Classify(Other(), 1), Is.EqualTo(AppStateFailureAction.ForceSnapshot));
            Assert.That(AppStateRecovery.Classify(Other(), 2), Is.EqualTo(AppStateFailureAction.GiveUp));
        }

        [Test]
        public void Classify_MissingKey_RetriesWithSnapshotThenBlocks()
        {
            Assert.That(AppStateRecovery.Classify(MissingKey(), 1), Is.EqualTo(AppStateFailureAction.ForceSnapshot));
            Assert.That(AppStateRecovery.Classify(MissingKey(), 2), Is.EqualTo(AppStateFailureAction.Block));
        }

        [Test]
        public void BlockedCollections_DrainReturnsAndClears()
        {
            var blocked = new BlockedCollections();
            blocked.Add("regular");
            blocked.Add("regular");
            blocked.Add("critical_block");

            Assert.That(blocked.Count, Is.EqualTo(2));
            Assert.That(blocked.Drain(), Is.EquivalentTo(new[] { "regular", "critical_block" }));
            Assert.That(blocked.Count, Is.EqualTo(0));
            Assert.That(blocked.Drain(), Is.Empty);
        }

        [Test]
        public async Task DecodePatches_WithoutTheKey_ThrowsMissingKeyBoom()
        {
            var keys = new InMemorySignalKeyStore();
            var patch = new SyncdPatch
            {
                KeyId = new KeyId { Id = ByteString.CopyFrom(1, 2, 3) },
                Version = new SyncdVersion { Version = 1 },
            };

            var ex = Assert.ThrowsAsync<Boom>(async () =>
                await ChatUtils.DecodePatches("regular", new List<SyncdPatch> { patch }, new LTHashState(), keys, 0, new DefaultLogger { Level = LogLevel.Fatal }, true));
            await Task.CompletedTask;

            Assert.That(AppStateRecovery.IsMissingKeyError(ex), Is.True);
        }
    }
}
