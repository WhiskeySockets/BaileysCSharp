using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Utils
{
    public class PreKeyUploaderTests
    {
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class Fixture
        {
            public AuthenticationCreds Creds { get; } = AuthenticationUtils.InitAuthCreds();
            public TransactionalSignalKeyStore Keys { get; }
            public FakeTimeProvider Time { get; } = new();
            public ConcurrentQueue<BinaryNode> Queries { get; } = new();
            public int CredsUpdates;
            public Func<BinaryNode, CancellationToken, Task<BinaryNode>> Handler { get; set; }
            public PreKeyUploader Uploader { get; }
            private int tag;

            public Fixture(Func<bool>? isOpen = null)
            {
                Keys = new TransactionalSignalKeyStore(new InMemorySignalKeyStore(), Quiet);
                Handler = (_, _) => Task.FromResult(new BinaryNode("iq"));
                Uploader = new PreKeyUploader(Creds, Keys, async (node, ct) =>
                {
                    Queries.Enqueue(node);
                    return await Handler(node, ct).ConfigureAwait(false);
                }, () => Interlocked.Increment(ref CredsUpdates), () => "t" + Interlocked.Increment(ref tag), Time, Quiet, isOpen);
            }

            public IEnumerable<BinaryNode> Uploads => Queries.Where(IsUpload);
            public static bool IsUpload(BinaryNode n) => n.attrs.GetValueOrDefault("type") == "set" && n.attrs.GetValueOrDefault("xmlns") == "encrypt" && n.content is BinaryNode[] c && c.Any(x => x.tag == "list");
            public static int KeyCount(BinaryNode upload) => ((BinaryNode[])upload.content!).Single(x => x.tag == "list").content is BinaryNode[] k ? k.Length : 0;

            public static BinaryNode CountResponse(int value) => new("iq", new BinaryNode("count") { attrs = { ["value"] = value.ToString() } });

            /// <summary>Advances the fake clock until the task completes (backoff delays).</summary>
            public async Task Drive(Task task)
            {
                var deadline = DateTime.UtcNow + Timeout;
                while (!task.IsCompleted && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5);
                    Time.Advance(TimeSpan.FromSeconds(1));
                }
            }
        }

        [Test]
        public async Task ConcurrentUploads_ShareOneInFlightUpload()
        {
            var f = new Fixture();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Handler = async (_, _) => { await gate.Task; return new BinaryNode("iq"); };

            var a = f.Uploader.UploadPreKeysAsync(5);
            var b = f.Uploader.UploadPreKeysAsync(5);
            var c = f.Uploader.UploadPreKeysAsync(30);
            Assert.That(SpinWait.SpinUntil(() => f.Queries.Count == 1, Timeout), Is.True);
            Assert.That(b, Is.SameAs(a));
            Assert.That(c, Is.SameAs(a));

            gate.SetResult();
            await Task.WhenAll(a, b, c).WaitAsync(Timeout);

            Assert.That(f.Uploads.Count(), Is.EqualTo(1));
            Assert.That(Fixture.KeyCount(f.Uploads.Single()), Is.EqualTo(5));

            // after completion a new upload may start
            await f.Uploader.UploadPreKeysAsync(5).WaitAsync(Timeout);
            Assert.That(f.Uploads.Count(), Is.EqualTo(2));
        }

        [Test]
        public async Task KeyGeneration_UpdatesCredsAndStoresKeys_InOneTransaction()
        {
            var f = new Fixture();
            await f.Uploader.UploadPreKeysAsync(5).WaitAsync(Timeout);

            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6));
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(6));
            // one update for the allocation (before the upload) and one for the commit (after the server confirmed)
            Assert.That(f.CredsUpdates, Is.EqualTo(2));
            for (var i = 1; i <= 5; i++)
                Assert.That(await f.Keys.GetOneAsync(SignalKeyTypes.PreKey, i.ToString()), Is.Not.Null);
        }

        [Test]
        public async Task FailedUpload_IsRetriedWithBackoff_AndReusesTheSameNode()
        {
            var f = new Fixture();
            var calls = 0;
            f.Handler = (_, _) => ++calls <= 2 ? throw new Boom("nope", new BoomData(500)) : Task.FromResult(new BinaryNode("iq"));

            var task = f.Uploader.UploadPreKeysAsync(5);
            await Task.Delay(50);
            // backoff 1 s then 2 s: nothing happens before the clock moves
            Assert.That(f.Queries.Count, Is.EqualTo(1));
            await f.Drive(task);
            await task.WaitAsync(Timeout);

            Assert.That(f.Queries.Count, Is.EqualTo(3));
            // the keys were generated once: every attempt uploaded the same node, the id range advanced only once
            Assert.That(f.Queries.Distinct().Count(), Is.EqualTo(1));
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6));
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(6));
        }

        [Test]
        public async Task FirstUnuploadedPreKeyId_IsOnlyCommittedAfterTheServerConfirmed()
        {
            var f = new Fixture();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Handler = async (_, _) => { await gate.Task; return new BinaryNode("iq"); };

            var task = f.Uploader.UploadPreKeysAsync(5);
            Assert.That(SpinWait.SpinUntil(() => f.Queries.Count == 1, Timeout), Is.True);
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6), "the allocation is visible at once");
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(1), "but the keys are not marked as uploaded yet");

            gate.SetResult();
            await task.WaitAsync(Timeout);
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(6));
        }

        [Test]
        public async Task PermanentFailure_LeavesTheKeysUnuploaded_AndTheNextUploadReusesThem()
        {
            var f = new Fixture();
            f.Handler = (_, _) => throw new Boom("nope", new BoomData(500));

            var task = f.Uploader.UploadPreKeysAsync(5);
            await f.Drive(task);
            Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Timeout));
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6));
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(1));
            var firstKeys = f.Queries.First();

            // the next attempt uploads the same generated keys instead of generating new ones
            f.Handler = (_, _) => Task.FromResult(new BinaryNode("iq"));
            await f.Uploader.UploadPreKeysAsync(5).WaitAsync(Timeout);
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6));
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(6));
            Assert.That(Fixture.KeyCount(f.Uploads.Last()), Is.EqualTo(5));
            var ids = (BinaryNode n) => ((BinaryNode[])((BinaryNode[])n.content!).Single(x => x.tag == "list").content!).Select(k => Convert.ToHexString((byte[])((BinaryNode[])k.content!)[0].content!)).ToArray();
            Assert.That(ids(f.Uploads.Last()), Is.EqualTo(ids(firstKeys)));
        }

        [Test]
        public async Task Upload_ReusesGeneratedButUnuploadedKeys_AndGeneratesOnlyTheShortfall()
        {
            var f = new Fixture();
            f.Handler = (_, _) => throw new Boom("nope", new BoomData(500));
            var failed = f.Uploader.UploadPreKeysAsync(5);
            await f.Drive(failed);
            Assert.ThrowsAsync<Boom>(async () => await failed.WaitAsync(Timeout));
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(6));

            f.Handler = (_, _) => Task.FromResult(new BinaryNode("iq"));
            await f.Uploader.UploadPreKeysAsync(8).WaitAsync(Timeout);

            // 5 were already generated, only 3 are new
            Assert.That(Fixture.KeyCount(f.Uploads.Last()), Is.EqualTo(8));
            Assert.That(f.Creds.NextPreKeyId, Is.EqualTo(9));
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(9));
        }

        [Test]
        public async Task Upload_OnAClosedSocket_BailsOutBeforeTheNetworkCall()
        {
            var f = new Fixture(isOpen: () => false);

            var task = f.Uploader.UploadPreKeysAsync(5);
            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Timeout));

            Assert.That(ex!.Data.StatusCode, Is.EqualTo(428));
            Assert.That(f.Queries, Is.Empty);
            // the generated keys stay available for the next connection
            Assert.That(f.Creds.FirstUnuploadedPreKeyId, Is.EqualTo(1));
        }

        [Test]
        public async Task Upload_DefaultCountIsTheWaWebBatch()
        {
            var f = new Fixture();
            await f.Uploader.UploadPreKeysAsync().WaitAsync(Timeout);
            Assert.That(Fixture.KeyCount(f.Uploads.Single()), Is.EqualTo(Core.WABinary.Constants.INITIAL_PREKEY_COUNT));
        }

        [Test]
        public async Task UploadFailure_AfterThreeRetries_Throws()
        {
            var f = new Fixture();
            f.Handler = (_, _) => throw new Boom("nope", new BoomData(500));

            var task = f.Uploader.UploadPreKeysAsync(5);
            await f.Drive(task);

            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Timeout));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(500));
            Assert.That(f.Queries.Count, Is.EqualTo(4));

            // the in-flight slot is released
            f.Handler = (_, _) => Task.FromResult(new BinaryNode("iq"));
            await f.Uploader.UploadPreKeysAsync(5).WaitAsync(Timeout);
        }

        [Test]
        public async Task Upload_TimesOutAfter30Seconds_With408()
        {
            var f = new Fixture();
            f.Handler = async (_, ct) => { await Task.Delay(System.Threading.Timeout.Infinite, ct); return new BinaryNode("iq"); };

            var task = f.Uploader.UploadPreKeysAsync(5);
            Assert.That(SpinWait.SpinUntil(() => f.Queries.Count == 1, Timeout), Is.True);
            f.Time.Advance(TimeSpan.FromMilliseconds(Core.WABinary.Constants.UPLOAD_TIMEOUT + 1));

            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Timeout));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(408));
        }

        [Test]
        public void Constants_MatchUpstream()
        {
            Assert.That(Core.WABinary.Constants.MIN_PREKEY_COUNT, Is.EqualTo(5));
            Assert.That(Core.WABinary.Constants.INITIAL_PREKEY_COUNT, Is.EqualTo(812));
            Assert.That(Core.WABinary.Constants.UPLOAD_TIMEOUT, Is.EqualTo(30000));
        }

        [Test]
        public async Task IfRequired_ServerEmpty_UploadsInitialCount()
        {
            var f = new Fixture();
            f.Handler = (n, _) => Task.FromResult(n.content is BinaryNode[] c && c[0].tag == "count" ? Fixture.CountResponse(0) : new BinaryNode("iq"));

            await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout);

            Assert.That(Fixture.KeyCount(f.Uploads.Single()), Is.EqualTo(Core.WABinary.Constants.INITIAL_PREKEY_COUNT));
        }

        [Test]
        public async Task IfRequired_ServerLow_UploadsTheFullBatch()
        {
            var f = new Fixture();
            f.Handler = (n, _) => Task.FromResult(n.content is BinaryNode[] c && c[0].tag == "count" ? Fixture.CountResponse(3) : new BinaryNode("iq"));

            await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout);

            Assert.That(Fixture.KeyCount(f.Uploads.Single()), Is.EqualTo(Core.WABinary.Constants.INITIAL_PREKEY_COUNT));
        }

        [TestCase(5, true)]
        [TestCase(6, false)]
        public async Task IfRequired_TriggersWhenTheServerCountIsAtOrBelowTheMinimum(int serverCount, bool uploads)
        {
            var f = new Fixture();
            f.Handler = (n, _) => Task.FromResult(Fixture.CountResponse(serverCount));

            await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout);

            Assert.That(f.Uploads.Count(), Is.EqualTo(uploads ? 1 : 0));
        }

        [Test]
        public async Task IfRequired_ServerHealthy_NoUpload()
        {
            var f = new Fixture();
            f.Handler = (n, _) => Task.FromResult(Fixture.CountResponse(50));

            await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout);

            Assert.That(f.Uploads, Is.Empty);
        }

        [Test]
        public async Task IfRequired_CurrentPreKeyMissingLocally_Uploads()
        {
            var f = new Fixture();
            f.Creds.NextPreKeyId = 40; // pre-key 39 is not in the store
            f.Handler = (n, _) => Task.FromResult(Fixture.CountResponse(50));

            await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout);

            Assert.That(f.Uploads.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task IfRequired_NeverThrows_WhenTheCountQueryFails()
        {
            var f = new Fixture();
            f.Handler = (_, _) => throw new Boom("offline", new BoomData(428));

            Assert.DoesNotThrowAsync(async () => await f.Uploader.UploadPreKeysToServerIfRequiredAsync().WaitAsync(Timeout));
            await Task.CompletedTask;
        }

        [Test]
        public void NextPreKeyId_IsSigned_NoUnderflowOnZero()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.NextPreKeyId = 0;
            Assert.That(creds.NextPreKeyId - 1, Is.EqualTo(-1));
        }

        [Test]
        public async Task Digest_WithDigestNode_Succeeds_AndSendsTheUpstreamNode()
        {
            var f = new Fixture();
            f.Handler = (_, _) => Task.FromResult(new BinaryNode("iq", new BinaryNode("digest")));

            await f.Uploader.DigestKeyBundleAsync().WaitAsync(Timeout);

            var node = f.Queries.Single();
            Assert.That(node.tag, Is.EqualTo("iq"));
            Assert.That(node.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Core.WABinary.Constants.S_WHATSAPP_NET, ["type"] = "get", ["xmlns"] = "encrypt" }));
            Assert.That(((BinaryNode[])node.content!).Single().tag, Is.EqualTo("digest"));
        }

        [Test]
        public async Task Digest_WithoutDigestNode_UploadsPreKeys_AndThrows()
        {
            var f = new Fixture();

            Assert.ThrowsAsync<InvalidOperationException>(async () => await f.Uploader.DigestKeyBundleAsync().WaitAsync(Timeout));
            await Task.CompletedTask;

            Assert.That(f.Uploads.Count(), Is.EqualTo(1));
            Assert.That(Fixture.KeyCount(f.Uploads.Single()), Is.EqualTo(Core.WABinary.Constants.INITIAL_PREKEY_COUNT));
        }

        [Test]
        public async Task Rotate_SendsRotateNode_AndPersistsTheNewSignedPreKey()
        {
            var f = new Fixture();
            var oldId = f.Creds.SignedPreKey.KeyId;
            var oldPublic = f.Creds.SignedPreKey.Public;

            await f.Uploader.RotateSignedPreKeyAsync().WaitAsync(Timeout);

            var node = f.Queries.Single();
            Assert.That(node.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Core.WABinary.Constants.S_WHATSAPP_NET, ["type"] = "set", ["xmlns"] = "encrypt" }));
            var rotate = ((BinaryNode[])node.content!).Single();
            Assert.That(rotate.tag, Is.EqualTo("rotate"));
            var skey = ((BinaryNode[])rotate.content!).Single();
            Assert.That(skey.tag, Is.EqualTo("skey"));
            Assert.That(((BinaryNode[])skey.content!).Select(x => x.tag), Is.EqualTo(new[] { "id", "value", "signature" }));

            Assert.That(f.Creds.SignedPreKey.KeyId, Is.EqualTo(oldId + 1));
            Assert.That(f.Creds.SignedPreKey.Public, Is.Not.EqualTo(oldPublic));
            Assert.That(f.CredsUpdates, Is.EqualTo(1));
        }

        [Test]
        public async Task Rotate_QueryFailure_KeepsTheOldSignedPreKey()
        {
            var f = new Fixture();
            var oldId = f.Creds.SignedPreKey.KeyId;
            f.Handler = (_, _) => throw new Boom("fail", new BoomData(500));

            Assert.ThrowsAsync<Boom>(async () => await f.Uploader.RotateSignedPreKeyAsync().WaitAsync(Timeout));
            await Task.CompletedTask;

            Assert.That(f.Creds.SignedPreKey.KeyId, Is.EqualTo(oldId));
            Assert.That(f.CredsUpdates, Is.EqualTo(0));
        }
    }
}
