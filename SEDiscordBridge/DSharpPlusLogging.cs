using Microsoft.Extensions.Logging;
using NLog;
using System;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;
using NLogLevel = NLog.LogLevel;

namespace SEDiscordBridge
{
    /// <summary>
    /// Sends DSharpPlus log messages to the Torch log (NLog logger "DSharpPlus").
    /// Without it DSharpPlus writes only to the console, so reconnects and errors left no trace in Torch-*.log.
    /// </summary>
    public sealed class DSharpPlusLoggerFactory : ILoggerFactory
    {
        private readonly MsLogLevel _minimumLevel;

        public DSharpPlusLoggerFactory(MsLogLevel minimumLevel)
        {
            _minimumLevel = minimumLevel;
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
        {
            return new DSharpPlusLogger(_minimumLevel);
        }

        // DSharpPlus may add its console provider; everything already goes to NLog, so it is ignored.
        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    internal sealed class DSharpPlusLogger : Microsoft.Extensions.Logging.ILogger
    {
        private static readonly Logger NLogger = LogManager.GetLogger("DSharpPlus");

        private readonly MsLogLevel _minimumLevel;

        public DSharpPlusLogger(MsLogLevel minimumLevel)
        {
            _minimumLevel = minimumLevel;
        }

        public bool IsEnabled(MsLogLevel logLevel)
        {
            return logLevel != MsLogLevel.None && logLevel >= _minimumLevel;
        }

        public IDisposable BeginScope<TState>(TState state)
        {
            return NullScope.Instance;
        }

        public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);

            // Routine floods and repeated errors of a Discord outage (see DiscordOutage) go to Debug.
            if (IsRoutineMessage(logLevel, eventId, message, exception)
                || (logLevel == MsLogLevel.Error && DiscordOutage.HideLibraryError(eventId.Name, exception)))
            {
                logLevel = MsLogLevel.Debug;
                if (!IsEnabled(logLevel))
                    return;
            }

            if (!string.IsNullOrEmpty(eventId.Name))
                message = $"[{eventId.Name}] {message}";

            NLogger.Log(ToNLogLevel(logLevel, ref message), exception, message);
        }

        /// <summary>
        /// Routine messages that come in floods, so they are logged as Debug:
        /// - Warning "Pre-emptive ratelimit triggered": DSharpPlus waits before a request on its own; one burst
        ///   of messages gave 1359 lines in a minute;
        /// - Warning "Unknown event": gateway events this DSharpPlus version does not know,
        ///   e.g. GUILD_AUDIT_LOG_ENTRY_CREATE;
        /// - Error "Ratelimit hit, requeueing request": Discord answered 429, DSharpPlus waits and sends the
        ///   request again by itself; seen after each restart when join messages go out in a burst;
        /// - Error WebSocketReceiveFailure "Socket handler suppressed an exception" with a
        ///   NullReferenceException: a DSharpPlus bug inside HandleSocketMessageAsync when the connection
        ///   drops (28 in 4 days on prod), harmless: the library reconnects. Other exceptions stay errors;
        /// - Critical "Connection terminated (code, message)" (ConnectionClose): the plugin already logs
        ///   each close as "Discord connection closed", so this was the second line of every drop.
        /// </summary>
        private static bool IsRoutineMessage(MsLogLevel level, EventId eventId, string message, Exception exception)
        {
            switch (level)
            {
                case MsLogLevel.Warning:
                    return eventId.Name == "RatelimitPreemptive"
                        || (eventId.Name == "WebSocketReceive" && message.StartsWith("Unknown event", StringComparison.Ordinal));
                case MsLogLevel.Error:
                    return (eventId.Name == "RatelimitHit" && message.IndexOf("requeueing", StringComparison.Ordinal) >= 0)
                        || (eventId.Name == "WebSocketReceiveFailure" && exception is NullReferenceException);
                case MsLogLevel.Critical:
                    return eventId.Name == "ConnectionClose";
                default:
                    return false;
            }
        }

        /// <summary>
        /// Torch writes only Info and above to Torch-*.log, so Debug and Trace are written as Info with
        /// their level in the text. Critical becomes Error with its level in the text (the routine
        /// ConnectionClose one is Debug by now, see IsRoutineMessage).
        /// </summary>
        private static NLogLevel ToNLogLevel(MsLogLevel level, ref string message)
        {
            switch (level)
            {
                case MsLogLevel.Trace:
                case MsLogLevel.Debug:
                    message = $"[{level}] {message}";
                    return NLogLevel.Info;
                case MsLogLevel.Information:
                    return NLogLevel.Info;
                case MsLogLevel.Warning:
                    return NLogLevel.Warn;
                case MsLogLevel.Error:
                    return NLogLevel.Error;
                default:
                    message = $"[{level}] {message}";
                    return NLogLevel.Error;
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new NullScope();

            public void Dispose() { }
        }
    }
}
