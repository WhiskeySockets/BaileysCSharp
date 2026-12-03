using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Tests.Auth
{
    internal sealed class RecordingLogger : ILogger
    {
        public LogLevel Level { get; set; }
        public List<string> Warnings { get; } = new();
        public List<string> Errors { get; } = new();

        public void Debug(object? obj, string message) { }
        public void Debug(string message) { }
        public void Error(Exception ex, string message) { lock (Errors) Errors.Add(message); }
        public void Error(object? obj, string message) { lock (Errors) Errors.Add(message); }
        public void Error(string message) { lock (Errors) Errors.Add(message); }
        public void Info(object? obj, string message) { }
        public void Info(string message) { }
        public void Raw(object obj, string message) { }
        public void Trace(object? obj, string message) { }
        public void Trace(string message) { }
        public void Warn(object? obj, string message) { lock (Warnings) Warnings.Add(message); }
        public void Warn(string message) { lock (Warnings) Warnings.Add(message); }
    }

    /// <summary>Decorator that counts calls and can be told to fail writes.</summary>
    internal sealed class SpyStore : ISignalKeyStore
    {
        private readonly ISignalKeyStore _inner;
        public SpyStore(ISignalKeyStore? inner = null) { _inner = inner ?? new InMemorySignalKeyStore(); }

        public int GetCalls;
        public int SetCalls;
        public int FailNextSets;
        public List<SignalDataSet> Written { get; } = new();

        public ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class
        {
            Interlocked.Increment(ref GetCalls);
            return _inner.GetAsync(type, ids, ct);
        }

        public ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
        {
            Interlocked.Increment(ref SetCalls);
            if (Interlocked.Decrement(ref FailNextSets) >= 0) throw new IOException("simulated write failure");
            lock (Written) Written.Add(data);
            return _inner.SetAsync(data, ct);
        }

        public ValueTask ClearAsync(CancellationToken ct = default) => _inner.ClearAsync(ct);
    }

    internal static class Keys
    {
        public static KeyPair Pair(byte seed) => new()
        {
            Private = Enumerable.Repeat(seed, 32).ToArray(),
            Public = Enumerable.Repeat((byte)(seed + 1), 32).ToArray()
        };

        public static SessionRecord Session(string version = "v1") => new() { Version = version };
    }
}
