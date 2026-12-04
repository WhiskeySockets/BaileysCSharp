using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;

namespace BaileysCSharp.Core.Socket
{
    /// <summary>Backoff settings of <see cref="WASocketSupervisor"/>: delay = InitialDelay * Multiplier^attempt, capped at MaxDelay.</summary>
    public sealed class ReconnectPolicy
    {
        public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(1);
        public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(60);
        public double Multiplier { get; set; } = 2;
        /// <summary>Random spread applied to each delay (0 = none, 0.2 = +-20 %).</summary>
        public double Jitter { get; set; }

        internal TimeSpan DelayFor(int attempt, Func<double>? random = null)
        {
            var ms = InitialDelay.TotalMilliseconds * Math.Pow(Math.Max(Multiplier, 1), attempt);
            ms = Math.Min(ms, MaxDelay.TotalMilliseconds);
            if (Jitter > 0)
            {
                ms *= 1 + Jitter * (2 * (random?.Invoke() ?? Random.Shared.NextDouble()) - 1);
            }
            return TimeSpan.FromMilliseconds(Math.Max(ms, 0));
        }
    }

    /// <summary>
    /// Keeps a WhatsApp connection alive by creating a new <see cref="WASocket"/> per connection (the Baileys model; a socket is single-use).
    /// Policy after a socket closed: restartRequired (515, expected right after pairing) reconnects immediately; loggedOut (401) and
    /// connectionReplaced (440) stop the supervisor; every other reason reconnects with exponential backoff (1 s .. 60 s by default).
    /// The supervisor disposes each socket it created once that socket closed; objects owned by the caller (keys, logger) are left alone.
    /// </summary>
    public sealed class WASocketSupervisor : IAsyncDisposable
    {
        private readonly Func<WASocket> factory;
        private readonly ReconnectPolicy policy;
        private readonly TimeProvider time;
        private readonly CancellationTokenSource disposeCts = new();
        private Task? runTask;

        /// <param name="factory">Creates a fresh socket for every connection. It must re-read config/credentials each time (e.g. creds.json written by the last session).</param>
        public WASocketSupervisor(Func<WASocket> factory, ReconnectPolicy? policy = null, TimeProvider? timeProvider = null)
        {
            this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
            this.policy = policy ?? new ReconnectPolicy();
            time = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Raised for every new socket before it connects: attach the event handlers for that socket here. Handlers are per socket
        /// (the previous socket and its emitter are disposed), so they never accumulate across reconnects.
        /// </summary>
        public event Func<WASocket, Task>? SocketCreated;

        /// <summary>The socket of the current connection attempt, if any.</summary>
        public WASocket? Current { get; private set; }

        /// <summary>Number of sockets created so far.</summary>
        public int ConnectionCount { get; private set; }

        /// <summary>Status code of the last close (Boom), when known.</summary>
        public int? LastStatusCode { get; private set; }

        /// <summary>
        /// Connects, waits for the socket to close, applies the policy and repeats until the policy says stop (logged out, connection
        /// replaced) or <paramref name="cancellationToken"/> is cancelled. Returns normally in both cases; the current socket is closed and disposed.
        /// </summary>
        public Task RunAsync(CancellationToken cancellationToken = default)
        {
            return runTask = RunLoopAsync(cancellationToken);
        }

        private async Task RunLoopAsync(CancellationToken external)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(external, disposeCts.Token);
            var ct = linked.Token;
            var attempt = 0;

            while (!ct.IsCancellationRequested)
            {
                WASocket? socket = null;
                var opened = false;
                int? status = null;
                try
                {
                    socket = factory();
                    Current = socket;
                    ConnectionCount++;

                    var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    socket.Ev.On(BaileysEvents.ConnectionUpdate, state =>
                    {
                        if (state.Connection == WAConnectionState.Open)
                        {
                            opened = true;
                        }
                        else if (state.Connection == WAConnectionState.Close)
                        {
                            closed.TrySetResult(state.LastDisconnect?.Error);
                        }
                    });

                    await RaiseSocketCreatedAsync(socket).ConfigureAwait(false);

                    // a failed connect ends the socket (close event), so the outcome is observed through `closed`
                    _ = ObserveAsync(socket.ConnectAsync());

                    Exception? error;
                    try
                    {
                        error = await closed.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        await socket.EndAsync().ConfigureAwait(false);
                        break;
                    }

                    status = (error as Boom)?.Data?.StatusCode;
                    LastStatusCode = status;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // factory / handler failure: treated like any other failed connection
                }
                finally
                {
                    DisposeSocket(socket);
                    if (ReferenceEquals(Current, socket)) Current = null;
                }

                if (status == (int)DisconnectReason.LoggedOut || status == (int)DisconnectReason.ConnectionReplaced)
                {
                    return;
                }

                if (opened)
                {
                    attempt = 0;
                }

                if (status == (int)DisconnectReason.RestartRequired)
                {
                    attempt = 0;
                    continue;
                }

                try
                {
                    await Task.Delay(policy.DelayFor(attempt), time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                attempt++;
            }
        }

        private async Task RaiseSocketCreatedAsync(WASocket socket)
        {
            var handlers = SocketCreated;
            if (handlers == null)
            {
                return;
            }
            foreach (Func<WASocket, Task> handler in handlers.GetInvocationList())
            {
                await handler(socket).ConfigureAwait(false);
            }
        }

        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // reported through the close event
            }
        }

        private static void DisposeSocket(WASocket? socket)
        {
            try
            {
                socket?.Dispose();
            }
            catch (Exception)
            {
                // best effort
            }
        }

        /// <summary>Stops <see cref="RunAsync"/> and closes the current socket.</summary>
        public async ValueTask DisposeAsync()
        {
            disposeCts.Cancel();
            var task = runTask;
            if (task != null)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // best effort
                }
            }
            disposeCts.Dispose();
        }
    }
}
