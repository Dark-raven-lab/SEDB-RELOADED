using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SEDiscordBridge
{
    /// <summary>
    /// Keeps a Discord outage short in the Torch log. While Discord cannot be reached, DSharpPlus logs two
    /// errors with full stack traces per connection attempt, and the watchdog rebuilds the client every 2 minutes;
    /// a 5-hour outage gave ~1250 errors and ~150 rebuild warnings. Now the first error of an outage is logged
    /// in full and the repeats go to Debug. An outage of 2 minutes or more gets one "unreachable" line and a
    /// reminder every 30 minutes; when the connection is back, one line sums up what went to Debug.
    /// Static: the outage outlives the clients the watchdog rebuilds.
    /// </summary>
    internal static class DiscordOutage
    {
        // Short drops (Discord's routine reconnects, a minute of network trouble) are not announced; 2 minutes
        // is also when the watchdog starts rebuilding the client.
        private static readonly TimeSpan AnnounceAfter = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ReminderInterval = TimeSpan.FromMinutes(30);

        private static readonly object Lock = new object();
        private static bool _online;            // false until the first Ready: Torch may start while Discord is blocked
        private static DateTime? _sinceUtc;     // start of the current outage, null while connected
        private static bool _errorLogged;
        private static bool _announced;
        private static bool _rebuildLogged;
        private static int _hiddenErrors;
        private static int _hiddenRebuilds;
        private static DateTime _lastReminderUtc;

        /// <summary>
        /// The connection closed, a zombie was detected or the client was stopped: an outage may be starting.
        /// </summary>
        public static void Disconnected()
        {
            lock (Lock)
                GoOffline();
        }

        /// <summary>
        /// Connected again (Ready or Resumed). Ends the outage; if anything went to Debug, one line sums it up.
        /// </summary>
        public static void Connected()
        {
            string summary = null;
            lock (Lock)
            {
                _online = true;
                if (_sinceUtc == null)
                    return;

                if (_hiddenErrors > 0 || _hiddenRebuilds > 0)
                {
                    summary = $"Discord is reachable again after {FormatDuration(DateTime.UtcNow - _sinceUtc.Value)} "
                        + $"(unreachable since {SinceLocal:HH:mm}); {Counts()} were logged as Debug";
                }

                _sinceUtc = null;
                _errorLogged = false;
                _announced = false;
                _rebuildLogged = false;
                _hiddenErrors = 0;
                _hiddenRebuilds = 0;
            }

            if (summary != null)
                SEDiscordBridgePlugin.Log.Info(summary);
        }

        /// <summary>
        /// For DSharpPlus errors: true when this one repeats an error already logged in this outage and should go
        /// to Debug. Only connection failures and network errors of REST requests count, and only while not
        /// connected; any other error is always logged as it is.
        /// </summary>
        public static bool HideLibraryError(string eventName, Exception exception)
        {
            if (eventName != "ConnectionFailure" && !(eventName == "RestError" && IsNetworkError(exception)))
                return false;

            string warning = null;
            lock (Lock)
            {
                // While connected, an error is a single failed request, not an outage.
                if (_online)
                    return false;

                // Failing before any connection (e.g. Torch starting while Discord is blocked) also starts one.
                _sinceUtc ??= DateTime.UtcNow;

                if (!_errorLogged)
                {
                    _errorLogged = true;
                    return false;
                }

                _hiddenErrors++;
                warning = AnnounceOrRemind();
            }

            if (warning != null)
                SEDiscordBridgePlugin.Log.Warn(warning);
            return true;
        }

        /// <summary>
        /// For the watchdog's rebuild after being offline: true when a rebuild was already logged in this
        /// outage, so this one goes to Debug.
        /// </summary>
        public static bool HideRebuild()
        {
            lock (Lock)
            {
                GoOffline();

                if (!_rebuildLogged)
                {
                    _rebuildLogged = true;
                    return false;
                }

                _hiddenRebuilds++;
                return true;
            }
        }

        private static void GoOffline()
        {
            _online = false;
            _sinceUtc ??= DateTime.UtcNow;
        }

        /// <summary>
        /// The "unreachable" line once the outage reaches AnnounceAfter, then a reminder every ReminderInterval.
        /// Called under Lock; the caller writes the returned line outside it.
        /// </summary>
        private static string AnnounceOrRemind()
        {
            var now = DateTime.UtcNow;

            if (!_announced)
            {
                if (now - _sinceUtc.Value < AnnounceAfter)
                    return null;

                _announced = true;
                _lastReminderUtc = now;
                return $"Discord is unreachable since {SinceLocal:HH:mm}; repeated connection errors are logged as Debug "
                    + "until it is back, with a reminder every 30 min";
            }

            if (now - _lastReminderUtc < ReminderInterval)
                return null;

            _lastReminderUtc = now;
            return $"Discord is still unreachable since {SinceLocal:HH:mm}; {Counts()} logged as Debug so far";
        }

        private static DateTime SinceLocal => _sinceUtc.Value.ToLocalTime();

        private static string Counts()
        {
            return $"{_hiddenErrors} repeated connection error(s) and {_hiddenRebuilds} client rebuild(s)";
        }

        private static string FormatDuration(TimeSpan duration)
        {
            return duration < TimeSpan.FromMinutes(2)
                ? $"{duration.TotalSeconds:0} s"
                : $"{duration.TotalMinutes:0} min";
        }

        /// <summary>Timeouts and failed connections, as opposed to errors Discord returned.</summary>
        private static bool IsNetworkError(Exception exception)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                if (e is TaskCanceledException || e is TimeoutException || e is HttpRequestException
                    || e is WebException || e is SocketException || e is IOException)
                    return true;
            }
            return false;
        }
    }
}
