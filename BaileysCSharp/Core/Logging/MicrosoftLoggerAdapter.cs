using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;
using MsILogger = Microsoft.Extensions.Logging.ILogger;

namespace BaileysCSharp.Core.Logging
{
    /// <summary>
    /// Lets a <c>Microsoft.Extensions.Logging.ILogger</c> be used wherever the library wants a <see cref="ILogger"/>. Level mapping:
    /// Trace/Raw to Trace, Debug to Debug, Info to Information, Warn to Warning, Error to Error. A traced object is passed as its JSON
    /// (same serialization as <see cref="DefaultLogger"/>) in the <c>TraceObj</c> argument of the message template; exceptions are passed as
    /// the exception of the log call. <see cref="Level"/> is an additional minimum level applied before the inner logger's own filtering.
    /// </summary>
    public sealed class MicrosoftLoggerAdapter : ILogger
    {
        private readonly MsILogger inner;

        public MicrosoftLoggerAdapter(MsILogger inner)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
            Level = LogLevel.Trace;
        }

        public LogLevel Level { get; set; }

        private void Write(LogLevel level, MsLogLevel msLevel, Exception? exception, object? traceobj, string message)
        {
            if (Level > level || !inner.IsEnabled(msLevel))
                return;

            if (traceobj is Exception traceException && exception == null)
            {
                exception = traceException;
                traceobj = null;
            }

            if (traceobj == null)
            {
                inner.Log(msLevel, 0, exception, "{Message}", message);
                return;
            }

            string json;
            try { json = DefaultLogger.SerializeForLog(traceobj); }
            catch (Exception ex) { json = "<unserializable: " + ex.Message + ">"; }
            inner.Log(msLevel, 0, exception, "{Message} {TraceObj}", message, json);
        }

        public void Error(string message) => Write(LogLevel.Error, MsLogLevel.Error, null, null, message);
        public void Error(object? obj, string message) => Write(LogLevel.Error, MsLogLevel.Error, null, obj, message);
        public void Error(Exception ex, string message) => Write(LogLevel.Error, MsLogLevel.Error, ex, null, message);
        public void Warn(string message) => Write(LogLevel.Warn, MsLogLevel.Warning, null, null, message);
        public void Warn(object? obj, string message) => Write(LogLevel.Warn, MsLogLevel.Warning, null, obj, message);
        public void Info(string message) => Write(LogLevel.Info, MsLogLevel.Information, null, null, message);
        public void Info(object? obj, string message) => Write(LogLevel.Info, MsLogLevel.Information, null, obj, message);
        public void Debug(string message) => Write(LogLevel.Debug, MsLogLevel.Debug, null, null, message);
        public void Debug(object? obj, string message) => Write(LogLevel.Debug, MsLogLevel.Debug, null, obj, message);
        public void Trace(string message) => Write(LogLevel.Trace, MsLogLevel.Trace, null, null, message);
        public void Trace(object? obj, string message) => Write(LogLevel.Trace, MsLogLevel.Trace, null, obj, message);

        // Baileys' raw level is below trace: it maps to Trace and is only written when the level was set to Raw
        public void Raw(object obj, string message)
        {
            if (Level >= LogLevel.Raw)
                Write(LogLevel.Raw, MsLogLevel.Trace, null, obj, message);
        }
    }
}
