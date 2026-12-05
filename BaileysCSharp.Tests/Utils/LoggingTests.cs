using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using BaileysLogger = BaileysCSharp.Core.Logging.ILogger;
using BaileysLogLevel = BaileysCSharp.Core.Logging.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace BaileysCSharp.Tests.Utils
{
    public class LoggingTests
    {
        private sealed record Captured(MsLogLevel Level, string Message, Exception? Exception, string Formatted);

        private sealed class CapturingMsLogger : Microsoft.Extensions.Logging.ILogger
        {
            public readonly List<Captured> Entries = new();
            public MsLogLevel Minimum = MsLogLevel.Trace;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(MsLogLevel logLevel) => logLevel >= Minimum;
            public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add(new Captured(logLevel, state?.ToString() ?? "", exception, formatter(state, exception)));
        }

        private sealed class CapturingFactory(Microsoft.Extensions.Logging.ILogger logger) : ILoggerFactory
        {
            public string? Category;
            public void AddProvider(ILoggerProvider provider) { }
            public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) { Category = categoryName; return logger; }
            public void Dispose() { }
        }

        // ---------------------------------------------------------------- adapter

        [Test]
        public void Adapter_ForwardsEveryLevelToTheMatchingMicrosoftLevel()
        {
            var inner = new CapturingMsLogger();
            BaileysLogger log = new MicrosoftLoggerAdapter(inner);

            log.Trace("t"); log.Debug("d"); log.Info("i"); log.Warn("w"); log.Error("e");

            Assert.That(inner.Entries.Select(x => x.Level), Is.EqualTo(new[]
            {
                MsLogLevel.Trace, MsLogLevel.Debug, MsLogLevel.Information, MsLogLevel.Warning, MsLogLevel.Error
            }));
            Assert.That(inner.Entries.Select(x => x.Formatted), Is.EqualTo(new[] { "t", "d", "i", "w", "e" }));
        }

        [Test]
        public void Adapter_TraceObject_IsPassedAsJson()
        {
            var inner = new CapturingMsLogger();
            BaileysLogger log = new MicrosoftLoggerAdapter(inner);

            log.Info(new { id = "A1", n = 3 }, "message received");

            var entry = inner.Entries.Single();
            Assert.That(entry.Level, Is.EqualTo(MsLogLevel.Information));
            Assert.That(entry.Formatted, Is.EqualTo("message received {\"id\":\"A1\",\"n\":3}"));
        }

        [Test]
        public void Adapter_Exceptions_AreForwardedAsExceptions()
        {
            var inner = new CapturingMsLogger();
            BaileysLogger log = new MicrosoftLoggerAdapter(inner);
            var boom = new InvalidOperationException("bad");

            log.Error(boom, "failed");
            log.Warn(boom, "also");   // a traced exception is the exception of the call

            Assert.That(inner.Entries[0].Exception, Is.SameAs(boom));
            Assert.That(inner.Entries[0].Level, Is.EqualTo(MsLogLevel.Error));
            Assert.That(inner.Entries[0].Formatted, Is.EqualTo("failed"));
            Assert.That(inner.Entries[1].Exception, Is.SameAs(boom));
            Assert.That(inner.Entries[1].Level, Is.EqualTo(MsLogLevel.Warning));
        }

        [Test]
        public void Adapter_LevelProperty_FiltersBeforeTheInnerLogger_AndInnerFilteringApplies()
        {
            var inner = new CapturingMsLogger { Minimum = MsLogLevel.Information };
            var log = new MicrosoftLoggerAdapter(inner);

            log.Debug("filtered by the inner logger");
            log.Info("kept");
            log.Level = BaileysLogLevel.Error;
            log.Warn("filtered by Level");
            log.Error("kept too");

            Assert.That(inner.Entries.Select(x => x.Formatted), Is.EqualTo(new[] { "kept", "kept too" }));
        }

        [Test]
        public void Adapter_Raw_IsOnlyWrittenAtRawLevel_AsTrace()
        {
            var inner = new CapturingMsLogger();
            var log = new MicrosoftLoggerAdapter(inner);

            log.Raw(new { a = 1 }, "raw");
            Assert.That(inner.Entries, Is.Empty);

            log.Level = BaileysLogLevel.Raw;
            log.Raw(new { a = 1 }, "raw");
            Assert.That(inner.Entries.Single().Level, Is.EqualTo(MsLogLevel.Trace));
        }

        [Test]
        public void UseMicrosoftLogging_ReplacesTheConfigLogger()
        {
            var inner = new CapturingMsLogger();
            var factory = new CapturingFactory(inner);
            var config = new SocketConfig();

            var returned = config.UseMicrosoftLogging(factory);

            Assert.That(returned, Is.SameAs(config));
            Assert.That(factory.Category, Is.EqualTo("BaileysCSharp"));
            Assert.That(config.Logger, Is.InstanceOf<MicrosoftLoggerAdapter>());
            config.Logger.Warn("hello");
            Assert.That(inner.Entries.Single().Level, Is.EqualTo(MsLogLevel.Warning));
        }

        // ---------------------------------------------------------------- default logger

        private static JsonElement Single(StringWriter w)
        {
            var lines = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.That(lines, Has.Length.EqualTo(1));
            return JsonDocument.Parse(lines[0]).RootElement;
        }

        [Test]
        public void DefaultLogger_KeepsTheJsonShape()
        {
            var sw = new StringWriter();
            using (var log = new DefaultLogger(sw) { Level = BaileysLogLevel.Trace })
            {
                log.Info(new { id = "A1" }, "with object");
                log.Flush();
            }
            var json = Single(sw);
            Assert.That(json.GetProperty("level").GetInt32(), Is.EqualTo((int)BaileysLogLevel.Info));
            Assert.That(json.GetProperty("message").GetString(), Is.EqualTo("with object"));
            Assert.That(json.GetProperty("traceobj").GetProperty("id").GetString(), Is.EqualTo("A1"));
            Assert.That(json.TryGetProperty("hostname", out _), Is.True);
            Assert.That(json.TryGetProperty("time", out _), Is.True);
            Assert.That(json.TryGetProperty("error", out _), Is.False);
        }

        [Test]
        public void DefaultLogger_WithoutObjectOrException_HasNeitherTraceobjNorError()
        {
            var sw = new StringWriter();
            using (var log = new DefaultLogger(sw))
            {
                log.Debug("plain");
            }
            var json = Single(sw);
            Assert.That(json.TryGetProperty("traceobj", out _), Is.False);
            Assert.That(json.TryGetProperty("error", out _), Is.False);
        }

        [Test]
        public void DefaultLogger_ExceptionOverload_WritesTheMessageAsError()
        {
            var sw = new StringWriter();
            using (var log = new DefaultLogger(sw))
            {
                log.Error(new InvalidOperationException("kaboom"), "failed");
            }
            var json = Single(sw);
            Assert.That(json.GetProperty("level").GetInt32(), Is.EqualTo((int)BaileysLogLevel.Error));
            Assert.That(json.GetProperty("error").GetString(), Is.EqualTo("kaboom"));
        }

        [Test]
        public void DefaultLogger_LevelFilters()
        {
            var sw = new StringWriter();
            using (var log = new DefaultLogger(sw) { Level = BaileysLogLevel.Warn })
            {
                log.Trace("a"); log.Debug("b"); log.Info("c"); log.Warn("d"); log.Error("e");
            }
            var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("message").GetString());
            Assert.That(lines, Is.EqualTo(new[] { "d", "e" }));
        }

        [Test]
        public void DefaultLogger_KeepsCallOrder_AndDisposeDrains()
        {
            var sw = new StringWriter();
            var log = new DefaultLogger(sw);
            for (var i = 0; i < 500; i++) log.Info("m" + i);
            log.Dispose();

            var messages = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("message").GetString()).ToList();
            Assert.That(messages, Is.EqualTo(Enumerable.Range(0, 500).Select(i => "m" + i)));
        }

        private sealed class BlockingWriter : StringWriter
        {
            public readonly ManualResetEventSlim Entered = new();
            public readonly ManualResetEventSlim Release = new();
            public override void Write(string? value)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(30));
                base.Write(value);
            }
        }

        [Test]
        public void TwoLoggers_DoNotShareALock_ABlockedSinkDoesNotBlockTheOther()
        {
            var blocked = new BlockingWriter();
            var free = new StringWriter();
            using var slow = new DefaultLogger(blocked);
            using var fast = new DefaultLogger(free);

            slow.Info("stuck");
            Assert.That(blocked.Entered.Wait(TimeSpan.FromSeconds(10)), Is.True, "the slow writer is busy");

            // the calling thread of the blocked logger is not blocked either (queued)
            var caller = Task.Run(() => slow.Info("queued"));
            Assert.That(caller.Wait(TimeSpan.FromSeconds(5)), Is.True);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            fast.Info("not delayed");
            fast.Flush();
            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
            Assert.That(free.ToString(), Does.Contain("not delayed"));

            blocked.Release.Set();
        }

        [Test]
        public void ConcurrentLoggers_EachWriteTheirOwnCompleteLines()
        {
            const int perLogger = 300;
            var outputs = Enumerable.Range(0, 4).Select(_ => new StringWriter()).ToArray();
            var loggers = outputs.Select(o => new DefaultLogger(o)).ToArray();

            Parallel.For(0, loggers.Length, i =>
            {
                Parallel.For(0, perLogger, j => loggers[i].Info(new { logger = i, j }, "m"));
            });
            foreach (var l in loggers) l.Dispose();

            for (var i = 0; i < loggers.Length; i++)
            {
                var lines = outputs[i].ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.That(lines, Has.Length.EqualTo(perLogger));
                Assert.That(lines.All(l => JsonDocument.Parse(l).RootElement.GetProperty("traceobj").GetProperty("logger").GetInt32() == i), Is.True);
            }
        }

        [Test]
        public void DefaultLogger_NoStaticLockField()
        {
            var statics = typeof(DefaultLogger).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Where(f => f.FieldType == typeof(object));
            Assert.That(statics, Is.Empty);
        }

        [Test]
        public void DefaultLogger_UseAfterDispose_DoesNotThrow()
        {
            var log = new DefaultLogger(new StringWriter());
            log.Dispose();
            Assert.DoesNotThrow(() => { log.Info("late"); log.Flush(); log.Dispose(); });
        }
    }
}
