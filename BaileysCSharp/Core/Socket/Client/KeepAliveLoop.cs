using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>
    /// Per-instance keep-alive (Baileys socket.ts startKeepAliveRequest): every interval, if nothing was received for
    /// interval + 5 s the connection is considered lost, otherwise a ping is sent. <see cref="NotifyReceived"/> is called for every inbound frame.
    /// </summary>
    internal sealed class KeepAliveLoop
    {
        private readonly TimeSpan _interval;
        private readonly TimeProvider _time;
        private readonly Func<Task> _ping;
        private readonly Action<Exception> _onTimeout;
        private readonly Func<bool> _isOpen;
        private readonly ILogger? _logger;
        private long _lastRecvTicks; // DateTimeOffset UTC ticks, 0 = unset

        public KeepAliveLoop(TimeSpan interval, TimeProvider time, Func<Task> ping, Action<Exception> onTimeout, Func<bool> isOpen, ILogger? logger = null)
        {
            _interval = interval;
            _time = time;
            _ping = ping;
            _onTimeout = onTimeout;
            _isOpen = isOpen;
            _logger = logger;
        }

        public DateTimeOffset? LastReceived
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastRecvTicks);
                return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }

        public void NotifyReceived() => Interlocked.Exchange(ref _lastRecvTicks, _time.GetUtcNow().UtcTicks);

        public Task Start(CancellationToken ct)
        {
            // the timer is created before the loop task starts, so the first interval is measured from Start
            var timer = new PeriodicTimer(_interval, _time);
            return Task.Run(() => RunAsync(timer, ct));
        }

        private async Task RunAsync(PeriodicTimer timer, CancellationToken ct)
        {
            try
            {
                using var owned = timer;
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (Interlocked.Read(ref _lastRecvTicks) == 0)
                    {
                        NotifyReceived();
                    }

                    var diff = _time.GetUtcNow() - LastReceived!.Value;
                    if (diff.TotalMilliseconds > _interval.TotalMilliseconds + 5000)
                    {
                        // check if it's been a suspicious amount of time since the server responded; the network may be down
                        _onTimeout(new Boom("Connection was lost", new BoomData(408)));
                        return;
                    }

                    if (!_isOpen())
                    {
                        _logger?.Warn("keep alive called when WS not open");
                        continue;
                    }

                    // not awaited: a slow ping must not delay the next tick; failures are logged, never fatal
                    _ = SendPingAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
            catch (Exception ex)
            {
                _logger?.Error(ex, "Error in keep alive handler");
            }
        }

        private async Task SendPingAsync(CancellationToken ct)
        {
            try
            {
                await _ping().ConfigureAwait(false);
            }
            catch (Exception err) when (!ct.IsCancellationRequested)
            {
                _logger?.Error(err, "error in sending keep alive");
            }
            catch (Exception)
            {
                // cancelled / closed while stopping
            }
        }
    }
}
