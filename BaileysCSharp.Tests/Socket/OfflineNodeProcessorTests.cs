using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Baileys makeOfflineNodeProcessor: sequential, ordered, non-blocking, error tolerant.</summary>
    public class OfflineNodeProcessorTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private static BinaryNode Node(string tag, string id) => new BinaryNode(tag) { attrs = { ["id"] = id } };

        private static OfflineNodeProcessor Make(
            Dictionary<string, Func<BinaryNode, Task>> handlers,
            Func<bool>? isOpen = null,
            ConcurrentQueue<(Exception, string)>? errors = null,
            int batchSize = 10,
            Func<Task>? yield = null)
            => new(handlers, isOpen ?? (() => true), (ex, msg) => errors?.Enqueue((ex, msg)), yield, batchSize);

        [Test]
        public async Task Nodes_AreProcessedInArrivalOrder_NeverConcurrently()
        {
            var order = new ConcurrentQueue<string>();
            var running = 0;
            var overlapped = false;
            Func<BinaryNode, Task> handler = async node =>
            {
                if (Interlocked.Increment(ref running) > 1) overlapped = true;
                await Task.Delay(Random.Shared.Next(0, 3));
                order.Enqueue(node.attrs["id"]);
                Interlocked.Decrement(ref running);
            };
            var processor = Make(new() { ["message"] = handler, ["receipt"] = handler });

            for (var i = 0; i < 50; i++)
            {
                processor.Enqueue(i % 2 == 0 ? "message" : "receipt", Node("x", i.ToString()));
            }
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(order, Is.EqualTo(Enumerable.Range(0, 50).Select(i => i.ToString())));
            Assert.That(overlapped, Is.False);
        }

        [Test]
        public async Task Enqueue_DoesNotBlockTheCaller_WhileAHandlerIsRunning()
        {
            var gate = new TaskCompletionSource();
            var started = new TaskCompletionSource();
            var processor = Make(new()
            {
                ["message"] = async _ => { started.TrySetResult(); await gate.Task; },
            });

            processor.Enqueue("message", Node("message", "1"));
            await started.Task.WaitAsync(Timeout);

            // the reader/dispatcher path: enqueueing more must return immediately although the first handler is still running
            var enqueueTask = Task.Run(() =>
            {
                processor.Enqueue("message", Node("message", "2"));
                processor.Enqueue("message", Node("message", "3"));
            });
            await enqueueTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(processor.Pending, Is.EqualTo(2));

            gate.SetResult();
            await processor.WaitForIdleAsync().WaitAsync(Timeout);
            Assert.That(processor.Pending, Is.EqualTo(0));
        }

        [Test]
        public async Task LiveNodes_InterleavedWithOffline_DoNotWaitForTheBacklog_AndOfflineKeepsOrder()
        {
            // models the socket: offline nodes go through the processor, live nodes are handled inline
            var offlineOrder = new ConcurrentQueue<string>();
            var release = new TaskCompletionSource();
            var processor = Make(new()
            {
                ["message"] = async node => { await release.Task; offlineOrder.Enqueue(node.attrs["id"]); },
            });
            var live = new List<string>();

            void Dispatch(BinaryNode node)
            {
                if (node.attrs.ContainsKey("offline")) processor.Enqueue("message", node);
                else live.Add(node.attrs["id"]);
            }

            var stream = new[]
            {
                ("o1", true), ("l1", false), ("o2", true), ("l2", false), ("o3", true), ("l3", false),
            };
            foreach (var (id, offline) in stream)
            {
                var node = Node("message", id);
                if (offline) node.attrs["offline"] = "0";
                Dispatch(node);
            }

            // live nodes were handled while the offline backlog is still blocked
            Assert.That(live, Is.EqualTo(new[] { "l1", "l2", "l3" }));
            Assert.That(offlineOrder, Is.Empty);

            release.SetResult();
            await processor.WaitForIdleAsync().WaitAsync(Timeout);
            Assert.That(offlineOrder, Is.EqualTo(new[] { "o1", "o2", "o3" }));
        }

        [Test]
        public async Task HandlerException_IsReported_AndProcessingContinues()
        {
            var errors = new ConcurrentQueue<(Exception, string)>();
            var done = new ConcurrentQueue<string>();
            var processor = Make(new()
            {
                ["message"] = node =>
                {
                    if (node.attrs["id"] == "2") throw new InvalidOperationException("boom");
                    done.Enqueue(node.attrs["id"]);
                    return Task.CompletedTask;
                },
                ["receipt"] = node => Task.FromException(new InvalidOperationException("async boom")),
            }, errors: errors);

            processor.Enqueue("message", Node("message", "1"));
            processor.Enqueue("message", Node("message", "2"));
            processor.Enqueue("receipt", Node("receipt", "3"));
            processor.Enqueue("message", Node("message", "4"));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(done, Is.EqualTo(new[] { "1", "4" }));
            Assert.That(errors.Select(e => e.Item2), Is.EqualTo(new[] { "processing offline message", "processing offline receipt" }));
        }

        [Test]
        public async Task UnknownType_IsReported_AndSkipped()
        {
            var errors = new ConcurrentQueue<(Exception, string)>();
            var done = new ConcurrentQueue<string>();
            var processor = Make(new() { ["message"] = n => { done.Enqueue(n.attrs["id"]); return Task.CompletedTask; } }, errors: errors);

            processor.Enqueue("weird", Node("x", "1"));
            processor.Enqueue("message", Node("message", "2"));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(done, Is.EqualTo(new[] { "2" }));
            Assert.That(errors.Single().Item2, Is.EqualTo("processing offline node"));
        }

        [Test]
        public async Task ClosedConnection_StopsProcessing_AndDropsTheBacklog()
        {
            var open = true;
            var done = new ConcurrentQueue<string>();
            var processor = Make(new()
            {
                ["message"] = n => { done.Enqueue(n.attrs["id"]); if (n.attrs["id"] == "2") open = false; return Task.CompletedTask; },
            }, isOpen: () => open);

            for (var i = 1; i <= 5; i++) processor.Enqueue("message", Node("message", i.ToString()));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(done, Is.EqualTo(new[] { "1", "2" }));
            Assert.That(processor.Pending, Is.EqualTo(0));
        }

        [Test]
        public async Task Yields_AfterEveryBatch()
        {
            var yields = 0;
            var processor = Make(new() { ["message"] = _ => Task.CompletedTask }, batchSize: 3, yield: () => { Interlocked.Increment(ref yields); return Task.CompletedTask; });

            for (var i = 0; i < 10; i++) processor.Enqueue("message", Node("message", i.ToString()));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(yields, Is.EqualTo(3));
        }

        [Test]
        public async Task EnqueueAfterIdle_StartsANewLoop()
        {
            var done = new ConcurrentQueue<string>();
            var processor = Make(new() { ["message"] = n => { done.Enqueue(n.attrs["id"]); return Task.CompletedTask; } });

            processor.Enqueue("message", Node("message", "1"));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);
            processor.Enqueue("message", Node("message", "2"));
            await processor.WaitForIdleAsync().WaitAsync(Timeout);

            Assert.That(done, Is.EqualTo(new[] { "1", "2" }));
        }
    }
}
