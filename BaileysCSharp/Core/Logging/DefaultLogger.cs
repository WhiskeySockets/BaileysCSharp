using BaileysCSharp.Core.Utils.Json;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace BaileysCSharp.Core.Logging
{
    /// <summary>
    /// Default logger: one JSON object per line (<c>level</c>, <c>time</c>, <c>hostname</c>, optional <c>traceobj</c> / <c>error</c>, <c>message</c>).
    /// Every instance owns its queue and writer thread, so loggers of different sockets never block each other (there is no shared lock;
    /// only the console itself is shared, which is only touched for coloring). Entries are serialized on the calling thread (a snapshot of the
    /// traced object) and written asynchronously in call order per logger. <see cref="Flush"/> / <see cref="Dispose"/> drain the queue; pending
    /// entries are also flushed when the process exits.
    /// </summary>
    public class DefaultLogger : ILogger, IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new Base64Converter(), new ByteStringConverter(), new ProtoConverterFactory() },
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private static readonly string HostName = Dns.GetHostName();

        private readonly record struct Entry(string Json, LogLevel Level, TaskCompletionSource? Marker);

        private readonly Channel<Entry> queue = Channel.CreateUnbounded<Entry>(new UnboundedChannelOptions { SingleReader = true });
        private readonly TextWriter? output;
        private readonly bool ownsOutput;
        private readonly Thread writer;
        private int disposed;

        public LogLevel Level { get; set; }

        /// <summary>
        /// Writes to <paramref name="output"/>, or to the console (with colors for warnings and errors) when null. The writer is not disposed
        /// with the logger unless <paramref name="ownsOutput"/>.
        /// </summary>
        public DefaultLogger(TextWriter? output = null, bool ownsOutput = false)
        {
            this.output = output;
            this.ownsOutput = ownsOutput;
            writer = new Thread(WriteLoop) { IsBackground = true, Name = "BaileysCSharp.DefaultLogger" };
            writer.Start();

            var weak = new WeakReference<DefaultLogger>(this);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (weak.TryGetTarget(out var logger))
                    logger.Dispose();
            };
        }

        /// <summary>Waits until everything logged so far was written.</summary>
        public void Flush()
        {
            if (Volatile.Read(ref disposed) == 1)
                return;

            var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (queue.Writer.TryWrite(new Entry("", LogLevel.Trace, marker)))
                marker.Task.Wait(TimeSpan.FromSeconds(5));
        }

        /// <summary>Writes what is queued and stops the writer thread. Later calls are ignored.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
                return;

            queue.Writer.TryComplete();
            if (Thread.CurrentThread != writer)
                writer.Join(TimeSpan.FromSeconds(5));

            if (ownsOutput)
                output?.Dispose();
        }

        private void WriteLoop()
        {
            var reader = queue.Reader;
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var entry))
                {
                    try
                    {
                        if (entry.Marker == null)
                            WriteEntry(entry);
                    }
                    catch
                    {
                        // a failing sink must not kill the logger
                    }
                    entry.Marker?.TrySetResult();
                }
            }
        }

        private void WriteEntry(Entry entry)
        {
            if (output != null)
            {
                output.Write(entry.Json);
                output.Write('\n');
                output.Flush();
                return;
            }

            System.Diagnostics.Debug.WriteLine(entry.Json);

            var color = entry.Level switch
            {
                LogLevel.Error or LogLevel.Fatal => ConsoleColor.Red,
                LogLevel.Warn => ConsoleColor.Yellow,
                _ => (ConsoleColor?)null,
            };

            if (color == null)
            {
                Console.Write($"{entry.Json}\n");
                return;
            }

            // the console color is process-wide state: only the colored write is serialized, on the console's own writer
            lock (Console.Out)
            {
                Console.ForegroundColor = color.Value;
                try { Console.Write($"{entry.Json}\n"); }
                finally { Console.ResetColor(); }
            }
        }

        private void Log(LogLevel level, object? traceobj, string? error, string message)
        {
            if (Level > level || Volatile.Read(ref disposed) == 1)
                return;

            string json;
            try
            {
                json = JsonSerializer.Serialize(new
                {
                    level,
                    time = DateTime.Now,
                    hostname = HostName,
                    traceobj,
                    error,
                    message
                }, JsonOptions);
            }
            catch (Exception ex)
            {
                json = JsonSerializer.Serialize(new { level, time = DateTime.Now, hostname = HostName, error = "log serialization failed: " + ex.Message, message }, JsonOptions);
            }

            queue.Writer.TryWrite(new Entry(json, level, null));
        }

        public void Error(string message) => Log(LogLevel.Error, null, null, message);
        public void Error(object? obj, string message) => Log(LogLevel.Error, obj, null, message);
        public void Error(Exception ex, string message) => Log(LogLevel.Error, new { type = ex.GetType().FullName, trace = ex.ToString() }, ex.Message, message);
        public void Warn(object? obj, string message) => Log(LogLevel.Warn, obj, null, message);
        public void Warn(string message) => Log(LogLevel.Warn, null, null, message);
        public void Info(string message) => Log(LogLevel.Info, null, null, message);
        public void Info(object? obj, string message) => Log(LogLevel.Info, obj, null, message);
        public void Debug(string message) => Log(LogLevel.Debug, null, null, message);
        public void Debug(object? obj, string message) => Log(LogLevel.Debug, obj, null, message);
        public void Trace(string message) => Log(LogLevel.Trace, null, null, message);
        public void Trace(object? obj, string message) => Log(LogLevel.Trace, obj, null, message);

        public void Raw(object obj, string message)
        {
            // kept as it was: only emitted when the level is set to Raw
            if (Level >= LogLevel.Raw)
                Log(LogLevel.Raw, obj, null, message);
        }

        internal static string SerializeForLog(object? obj) => JsonSerializer.Serialize(obj, JsonOptions);
    }
}
