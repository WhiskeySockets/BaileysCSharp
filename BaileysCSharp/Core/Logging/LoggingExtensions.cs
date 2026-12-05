using BaileysCSharp.Core.Types;
using Microsoft.Extensions.Logging;

namespace BaileysCSharp.Core.Logging
{
    public static class LoggingExtensions
    {
        /// <summary>Routes the socket's logging to Microsoft.Extensions.Logging (category <paramref name="category"/>). Returns the config for chaining.</summary>
        public static SocketConfig UseMicrosoftLogging(this SocketConfig config, ILoggerFactory loggerFactory, string category = "BaileysCSharp")
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            return config.UseMicrosoftLogging(loggerFactory.CreateLogger(category));
        }

        /// <summary>Routes the socket's logging to an existing Microsoft.Extensions.Logging logger. Returns the config for chaining.</summary>
        public static SocketConfig UseMicrosoftLogging(this SocketConfig config, Microsoft.Extensions.Logging.ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(config);
            config.Logger = new MicrosoftLoggerAdapter(logger);
            return config;
        }
    }
}
