using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Torch.API.Managers;
using Torch.API.Session;
using Torch.Commands;
using VRage.Game;
using VRage.Game.ModAPI;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SEDiscordBridge
{
    public partial class DiscordBridge
    {
        private static SEDiscordBridgePlugin Plugin;
        private string lastMessage = "";
        private ulong botId = 0;
        public DiscordConfiguration DiscordConfiguration { get; set; }
        public bool Ready { get; set; } = false;
        public static DiscordClient Discord { get; set; }

        // This bridge's own client. The static Discord points at the newest one, which after a
        // watchdog rebuild is not this one, so stopping must not go through the static.
        private DiscordClient _client;
        private int _connectStarted;
        private volatile bool _stopped;
        private string _pendingStatusMessage;

        /// <summary>Connect() was called, so the client is expected to be online.</summary>
        public bool ConnectStarted => Volatile.Read(ref _connectStarted) != 0;

        /// <summary>DSharpPlus gave up on a zombie connection; only a new client recovers.</summary>
        public bool IsZombie { get; private set; }

        /// <summary>Discord rejected the token; reconnecting is pointless until it is fixed.</summary>
        public bool AuthFailed { get; private set; }

        /// <summary>Gateway latency of this bridge's client, 0 until a heartbeat is acknowledged.</summary>
        public int Ping => _client?.Ping ?? 0;

        public DiscordBridge(SEDiscordBridgePlugin plugin)
        {
            Plugin = plugin;
            RegisterDiscord();
        }

        /// <summary>
        /// Disconnects and releases this bridge's client. Dispose disconnects synchronously, so it runs on
        /// the thread pool: the caller may be the session or crash handler.
        /// </summary>
        public void StopDiscord()
        {
            _stopped = true;
            Ready = false;
            // No SocketClosed comes from a stopped client; without this, the next client's failures
            // (after !sedb reload or a ping-0 rebuild) would count as errors while connected.
            DiscordOutage.Disconnected();

            var client = _client;
            if (client == null)
                return;

            // Detach at once: a new client may connect before this one is disposed, and both must not
            // relay the same Discord message into the game.
            client.MessageCreated -= Discord_MessageCreated;
            client.SocketClosed -= Discord_SocketError;
            client.Zombied -= Discord_Zombied;
            client.Ready -= Discord_Ready;
            client.Resumed -= Discord_Resumed;

            Task.Run(() =>
            {
                try
                {
                    client.Dispose();
                }
                catch (Exception e)
                {
                    SEDiscordBridgePlugin.Log.Warn(e, "Error while closing the Discord client");
                }
            });
        }

        /// <summary>
        /// Starts connecting once. DSharpPlus then reconnects by itself (AutoReconnect). Never "restart"
        /// the connection with DisconnectAsync + ConnectAsync: DisconnectAsync turns AutoReconnect off
        /// for the client's lifetime, which made every reconnect wait ~25 s for the status timer.
        /// </summary>
        public void Connect()
        {
            if (_client == null || Interlocked.Exchange(ref _connectStarted, 1) != 0)
                return;

            _client.ConnectAsync().ContinueWith(t =>
            {
                if (IsUnauthorized(t.Exception))
                {
                    AuthFailed = true;
                    SEDiscordBridgePlugin.Log.Error("Discord rejected the bot token. The bridge will not reconnect until the token is fixed and the bridge is reloaded (!sedb reload).");
                    return;
                }

                SEDiscordBridgePlugin.Log.Error(t.Exception?.GetBaseException(), "Could not connect to Discord");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// True when an UnauthorizedException is anywhere in the chain. DSharpPlus wraps it in a plain
        /// Exception("Authentication failed..."), so GetBaseException() stops at the wrapper.
        /// </summary>
        private static bool IsUnauthorized(Exception e)
        {
            for (var x = e; x != null; x = x.InnerException)
            {
                if (x is DSharpPlus.Exceptions.UnauthorizedException)
                    return true;
                if (x is AggregateException aggregate && aggregate.InnerExceptions.Count > 1)
                    return aggregate.InnerExceptions.Any(IsUnauthorized);
            }
            return false;
        }

        /// <summary>
        /// Sends a server status message (e.g. "Started") now, or as soon as the bot is connected:
        /// without PreLoad the bot only starts connecting when the session is loaded.
        /// </summary>
        public void SendStatusMessageWhenReady(string msg)
        {
            if (string.IsNullOrEmpty(msg))
                return;

            if (Ready)
            {
                // SendStatusMessage waits on REST calls; the caller may be the session thread.
                Task.Run(() => SendStatusMessage(null, msg));
                return;
            }

            Volatile.Write(ref _pendingStatusMessage, msg);

            // Ready may have come between the check above and the write.
            if (Ready)
                SendPendingStatusMessage();
        }

        /// <summary>
        /// Removes and returns the status message still waiting for Ready, so a rebuilt client can send it.
        /// </summary>
        public string TakePendingStatusMessage()
        {
            return Interlocked.Exchange(ref _pendingStatusMessage, null);
        }

        private void SendPendingStatusMessage()
        {
            var msg = TakePendingStatusMessage();
            if (msg != null)
                Task.Run(() => SendStatusMessage(null, msg));
        }

        private void RegisterDiscord()
        {
            if (string.IsNullOrEmpty(Plugin.Config.BotToken))
                return;

            try
            {
                DiscordConfiguration = new DiscordConfiguration {
                    Token = Plugin.Config.BotToken,
                    TokenType = TokenType.Bot,
                    AutoReconnect = true,
                    HttpTimeout = TimeSpan.FromSeconds(10),
                    MessageCacheSize = 2048,
                    LargeThreshold = 250,
                    Intents = DiscordIntents.AllUnprivileged | DiscordIntents.MessageContents,
                    LoggerFactory = new DSharpPlusLoggerFactory(ParseLogLevel(Plugin.Config.DiscordLogLevel)),
                };

                _client = new DiscordClient(DiscordConfiguration);
                Discord = _client;
            }
            catch (Exception e)
            {
                SEDiscordBridgePlugin.Log.Error(e, "Could not create the Discord client");
                return;
            }

            _client.MessageCreated += Discord_MessageCreated;
            _client.SocketClosed += Discord_SocketError;
            _client.Zombied += Discord_Zombied;
            _client.Ready += Discord_Ready;
            _client.Resumed += Discord_Resumed;

            // The connection starts in Connect(), called when the session is loaded or with PreLoad.
        }

        /// <summary>
        /// DiscordLogLevel from the config. Only level names count (Trace ... Critical); "None", numbers,
        /// empty or unknown text give Information, so a typo cannot switch the library's logs off.
        /// </summary>
        private static MsLogLevel ParseLogLevel(string value)
        {
            foreach (MsLogLevel level in Enum.GetValues(typeof(MsLogLevel)))
            {
                if (level != MsLogLevel.None && string.Equals(level.ToString(), value?.Trim(), StringComparison.OrdinalIgnoreCase))
                    return level;
            }

            return MsLogLevel.Information;
        }

        // Presence last sent to Discord; null after (re)connecting, so the next call sends it again.
        private string _lastStatusText;
        private UserStatus _lastUserStatus;
        private DateTime _lastStatusSentUtc;
        private readonly object _statusLock = new object();

        // Discord drops presence updates sent too often; the status timer ticks every StatusInterval (5 s).
        private static readonly TimeSpan MinStatusUpdateInterval = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Sets the bot's presence. Sent only when it changed: a new online state at once, a new text
        /// (sim speed, uptime) at most every 15 s. Sentis patches this method (adds {cpu}); keep its
        /// name, the "status" parameter and no overloads.
        /// </summary>
        public void SendStatus(string status, UserStatus userStatus)
        {
            var client = _client;
            if (!Ready || client == null || string.IsNullOrEmpty(status))
                return;

            var now = DateTime.UtcNow;
            lock (_statusLock)
            {
                var userStatusChanged = _lastStatusText == null || userStatus != _lastUserStatus;
                if (!userStatusChanged && (status == _lastStatusText || now - _lastStatusSentUtc < MinStatusUpdateInterval))
                    return;

                _lastStatusText = status;
                _lastUserStatus = userStatus;
                _lastStatusSentUtc = now;
            }

            client.UpdateStatusAsync(new DiscordActivity(status, ActivityType.Playing), userStatus).ContinueWith(t =>
            {
                // Not sent: forget it, so the next tick sends it again.
                ResetSentStatus();
                SEDiscordBridgePlugin.Log.Debug(t.Exception?.GetBaseException(), "Could not update the bot status");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void ResetSentStatus()
        {
            lock (_statusLock)
                _lastStatusText = null;
        }

        private Task Discord_Ready(DiscordClient discord, ReadyEventArgs e)
        {
            OnOnline("Discord connected");
            return Task.CompletedTask;
        }

        // After a routine reconnect (Discord's OP7, close code 4000) DSharpPlus resumes the session
        // and raises Resumed, not Ready. Without this, Ready stayed false: messages from the game
        // were dropped and ~2 minutes later the status timer rebuilt the whole client.
        private Task Discord_Resumed(DiscordClient discord, ReadyEventArgs e)
        {
            OnOnline("Discord session resumed");
            return Task.CompletedTask;
        }

        private void OnOnline(string logMessage)
        {
            // A new gateway session starts without the presence; the next timer tick sets it again.
            ResetSentStatus();
            Ready = true;
            SEDiscordBridgePlugin.Log.Info(logMessage);
            DiscordOutage.Connected();

            // Status messages that waited for the connection go first, then the pending "Started".
            if (HasQueuedStatusMessages)
                Task.Run(() => FlushStatusMessages(wait: true));
            if (HasQueuedChatMessages)
                Task.Run(() => FlushChatMessages(wait: true));
            SendPendingStatusMessage();
        }

        private Task Discord_SocketError(DiscordClient discord, SocketCloseEventArgs e)
        {
            Ready = false;
            DiscordOutage.Disconnected();

            SEDiscordBridgePlugin.Log.Warn($"Discord connection closed ({e.CloseCode}, '{e.CloseMessage}')");

            return Task.CompletedTask;
        }

        private Task Discord_Zombied(DiscordClient discord, ZombiedEventArgs e)
        {
            // While guilds are still downloading DSharpPlus only warns and keeps the connection open.
            if (!e.GuildDownloadCompleted)
            {
                SEDiscordBridgePlugin.Log.Warn($"Discord missed {e.Failures} heartbeat acknowledgements during the guild download; the connection is kept");
                return Task.CompletedTask;
            }

            // ReconnectAsync() did nothing useful here: it closes with 4002, and DSharpPlus closes with 4001
            // right after this event; it auto-reconnects only below 4001. The watchdog in the plugin's timer
            // sees IsZombie and rebuilds the client on its next tick.
            Ready = false;
            IsZombie = true;
            DiscordOutage.Disconnected();
            SEDiscordBridgePlugin.Log.Warn($"Discord connection is a zombie ({e.Failures} heartbeats not acknowledged); the client will be recreated");

            return Task.CompletedTask;
        }

        /// <summary>
        /// For other plugins: sends a message to the first chat channel, or the status channel without one.
        /// Returns at once; an error is logged.
        /// </summary>
        public static void SendDiscordMessageStatic(string message) {

            string channelToPostIn = Plugin.Config.ChatChannelId.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrEmpty(channelToPostIn)) {
                channelToPostIn = Plugin.Config.StatusChannelId;
            }

            if (string.IsNullOrEmpty(channelToPostIn)) {
                SEDiscordBridgePlugin.Log.Error("StatusChannelID or ChatChannelID MUST have a value. Cannot use SendDiscordMessageStatic.");
                return;
            }

            SendDiscordMessageStatic(message, channelToPostIn);
        }

        /// <summary>For other plugins: sends a message to a channel. Returns at once; an error is logged.</summary>
        public static void SendDiscordMessageStatic(string message, string channelID) {
            var client = Discord;
            if (client == null)
                return;

            _ = SendToChannelAsync(client, channelID, message);
        }

        private static async Task SendToChannelAsync(DiscordClient client, string channelId, string message)
        {
            try
            {
                var chann = await client.GetChannelAsync(ulong.Parse(channelId)).ConfigureAwait(false);
                await client.SendMessageAsync(chann, message).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SEDiscordBridgePlugin.Log.Error(e, $"SendDiscordMessageStatic: could not send to channel {channelId}");
            }
        }

        public async Task SendSimMessage(string msg)
        {
            try
            {
                if (Ready && Plugin.Config.SimChannel.Length > 0)
                {
                    DiscordChannel chann = await _client.GetChannelAsync(ulong.Parse(Plugin.Config.SimChannel)).ConfigureAwait(false);
                    // Admin-written text: its mentions (default "@here") ping as before.
                    msg = Plugin.Config.SimMessage.Replace("{ts}", Timestamp());
                    botId = (await _client.SendMessageAsync(chann, msg.Replace("/n", "\n")).ConfigureAwait(false)).Author.Id;
                }
            }
            catch (Exception e)
            {
                SEDiscordBridgePlugin.Log.Error(e);
            }
        }

        /// <summary>
        /// Sends a global chat message to the chat channels. Messages without a player behind them
        /// (server, other plugins) use ServerFormat when it is set and may be sent without a notification.
        /// </summary>
        public async Task SendChatMessage(string user, string msg, bool fromServer = false)
        {
            if (lastMessage.Equals(user + msg))
                return;

            var format = Plugin.Config.Format;
            var silent = false;
            if (fromServer)
            {
                if (!string.IsNullOrWhiteSpace(Plugin.Config.ServerFormat))
                    format = Plugin.Config.ServerFormat;
                silent = Plugin.Config.ServerSilent;
            }

            foreach (var chanID in Plugin.Config.ChatChannelId.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                EnqueueChatMessage(chanID, user, msg, format, silent);
            await FlushChatMessages(wait: true).ConfigureAwait(false);
        }

        public async Task SendFacChatMessage(string user, string msg, string facName)
        {
            // Entries are "Faction:channelId"; one without ':' is skipped instead of breaking the others.
            foreach (var entry in Plugin.Config.FactionChannels.Select(c => c.Split(':')).Where(p => p.Length > 1 && p[0].Equals(facName)).ToList())
                EnqueueChatMessage(entry[1], user, msg, Plugin.Config.FacFormat, silent: false);
            await FlushChatMessages(wait: true).ConfigureAwait(false);
        }

        /// <summary>A game chat message for one Discord channel, waiting to be sent.</summary>
        private sealed class QueuedChatMessage
        {
            public readonly DateTime CreatedUtc = DateTime.UtcNow;
            public string ChannelId;
            public string User;
            public string Text;
            public string Format;
            public bool Silent;
        }

        // Game chat goes through a queue like the status messages: before v3.0.8 a message that hit a
        // network error was lost (26 in 4 days on prod), and one sent while offline was dropped silently.
        // Static: messages queued by a bridge that the watchdog replaced are sent by the new one.
        private static readonly ConcurrentQueue<QueuedChatMessage> ChatQueue = new ConcurrentQueue<QueuedChatMessage>();
        private static readonly SemaphoreSlim ChatSendLock = new SemaphoreSlim(1, 1);

        public static bool HasQueuedChatMessages => !ChatQueue.IsEmpty;

        private static void EnqueueChatMessage(string channelId, string user, string text, string format, bool silent)
        {
            ChatQueue.Enqueue(new QueuedChatMessage
            {
                ChannelId = channelId,
                User = user,
                Text = text,
                // {ts} is the time of the message, also when it is sent later.
                Format = format.Replace("{ts}", Timestamp()),
                Silent = silent,
            });
        }

        /// <summary>
        /// Sends the queued chat messages in order while connected. Stops at the first network error and
        /// leaves that message first in the queue; the next reconnect, timer tick or chat message tries
        /// again. With wait, waits for a flush that is already running; without, returns at once.
        /// </summary>
        public async Task FlushChatMessages(bool wait)
        {
            if (ChatQueue.IsEmpty)
                return;

            if (wait)
                await ChatSendLock.WaitAsync().ConfigureAwait(false);
            else if (!await ChatSendLock.WaitAsync(0).ConfigureAwait(false))
                return;

            try
            {
                TrimQueue(ChatQueue, "Chat");

                var expired = 0;
                while (Ready && !_stopped && ChatQueue.TryPeek(out var item))
                {
                    if (DateTime.UtcNow - item.CreatedUtc > MaxQueuedMessageAge)
                    {
                        ChatQueue.TryDequeue(out _);
                        expired++;
                        continue;
                    }

                    if (!await TrySendChatMessage(item).ConfigureAwait(false))
                        break;

                    ChatQueue.TryDequeue(out _);
                }

                if (expired > 0)
                    SEDiscordBridgePlugin.Log.Warn($"Dropped {expired} chat message(s) older than {MaxQueuedMessageAge.TotalMinutes:0} min that could not be sent");
            }
            finally
            {
                ChatSendLock.Release();
            }
        }

        /// <summary>
        /// Sends a game chat message to one Discord channel. Each channel formats the original text.
        /// Returns false when it should be retried later (network error, timeout, Discord server error);
        /// true when it was sent or failed for good (logged and dropped, so the other channels still get
        /// their copy). Rate limits need no retry here: DSharpPlus waits and requeues the request itself.
        /// </summary>
        private async Task<bool> TrySendChatMessage(QueuedChatMessage item)
        {
            var formatted = item.Text;
            try
            {
                DiscordChannel chann = await _client.GetChannelAsync(ulong.Parse(item.ChannelId)).ConfigureAwait(false);

                var allowedMentions = new List<IMention>();
                formatted = await MentionNameToID(item.Text, chann, allowedMentions).ConfigureAwait(false);

                if (item.User != null)
                {
                    formatted = item.Format.Replace("{msg}", formatted).Replace("{p}", item.User).Replace("/n", "\n");
                    formatted = ExtendSubtextToAllLines(item.Format, formatted);
                }
                else
                    formatted = formatted.Replace("/n", "\n");

                botId = (await SendWithAllowedMentions(chann, formatted, allowedMentions, item.Silent).ConfigureAwait(false)).Author.Id;
                QueuedSendSucceeded();
                return true;
            }
            catch (Exception e)
            {
                // The watchdog stopped this bridge mid-send (any error, e.g. ObjectDisposedException):
                // the message stays queued for the new bridge.
                if (_stopped)
                    return false;

                if (IsTransientError(e))
                {
                    QueuedSendFailed(e);
                    return false;
                }

                SEDiscordBridgePlugin.Log.Error(e, $"Could not send chat message to Discord channel {item.ChannelId}: {formatted}");
                return true;
            }
        }

        /// <summary>
        /// Sends a status message. It goes through a queue: a message that cannot be sent because the
        /// connection is down or the request failed on the network waits there and is sent, in order,
        /// once the connection is back. Returns after this message was sent or queued.
        /// </summary>
        public void SendStatusMessage(string user, string msg, Torch.API.IPlayer obj = null)
        {
            if (_client == null || _stopped || Plugin.Config.StatusChannelId.Length == 0 || string.IsNullOrEmpty(msg))
                return;

            if (user != null)
            {
                if (user.StartsWith("ID:"))
                    return;

                // The player name is untrusted: "@everyone" or "<@&role>" in a name must not ping.
                // The admin-written template keeps its mentions.
                user = BreakMentions(user);

                if (obj != null && Plugin.Config.DisplaySteamId)
                    user = $"{user} ({obj.SteamId})";

                // {ts} is the time of the event, also when the message is sent later.
                msg = msg.Replace("{p}", user).Replace("{ts}", Timestamp());
            }

            StatusQueue.Enqueue(new QueuedStatusMessage(msg.Replace("/n", "\n")));
            FlushStatusMessages(wait: true);
        }

        /// <summary>A status message waiting to be sent, with the time it was created.</summary>
        private sealed class QueuedStatusMessage
        {
            public readonly DateTime CreatedUtc = DateTime.UtcNow;
            public readonly string Text;

            public QueuedStatusMessage(string text)
            {
                Text = text;
            }
        }

        // Static: messages queued by a bridge that the watchdog replaced are sent by the new one.
        private static readonly ConcurrentQueue<QueuedStatusMessage> StatusQueue = new ConcurrentQueue<QueuedStatusMessage>();
        private static readonly object StatusSendLock = new object();
        private static readonly TimeSpan StatusSendWait = TimeSpan.FromSeconds(30);

        // Limits of the status and chat queues, each.
        private const int MaxQueuedMessages = 50;
        private static readonly TimeSpan MaxQueuedMessageAge = TimeSpan.FromMinutes(5);

        // Failed sends from the status and chat queues since the last successful one.
        private static int _queuedSendFailures;

        public static bool HasQueuedStatusMessages => !StatusQueue.IsEmpty;

        /// <summary>
        /// A queued message hit a network error and waits for a retry. Only the first failure in a row is
        /// logged: when players leave in a burst, each queued message used to log its own warning.
        /// </summary>
        private static void QueuedSendFailed(Exception error)
        {
            if (Interlocked.Increment(ref _queuedSendFailures) == 1)
                SEDiscordBridgePlugin.Log.Warn($"Message to Discord not sent ({error.GetType().Name}); queued messages "
                    + "are sent when the connection is back, further failures are not logged");
        }

        /// <summary>A queued message was sent; after failures, one line says sending works again.</summary>
        private static void QueuedSendSucceeded()
        {
            var failures = Interlocked.Exchange(ref _queuedSendFailures, 0);
            if (failures > 0)
                SEDiscordBridgePlugin.Log.Info($"Sending to Discord works again after {failures} failed attempt(s)");
        }

        /// <summary>
        /// Drops the oldest messages above MaxQueuedMessages. Called only by a flush, under its lock: trimmed
        /// outside it, the queue could lose the message being sent, and the flush would then remove the
        /// next one after a successful send, so that one was lost without a trace.
        /// </summary>
        private static void TrimQueue<T>(ConcurrentQueue<T> queue, string kind)
        {
            var dropped = 0;
            while (queue.Count > MaxQueuedMessages && queue.TryDequeue(out _))
                dropped++;
            if (dropped > 0)
                SEDiscordBridgePlugin.Log.Warn($"{kind} message queue is full; dropped the {dropped} oldest message(s)");
        }

        /// <summary>
        /// Sends the queued status messages in order while connected. Stops at the first network error
        /// and leaves that message first in the queue; the next reconnect or timer tick tries again.
        /// With wait, waits up to 30 s for a flush that is already running (the "Stopped" message is
        /// sent right before the client is closed); without, returns at once if one is running.
        /// </summary>
        public void FlushStatusMessages(bool wait)
        {
            if (StatusQueue.IsEmpty)
                return;

            var lockTaken = false;
            try
            {
                if (wait)
                    Monitor.TryEnter(StatusSendLock, StatusSendWait, ref lockTaken);
                else
                    Monitor.TryEnter(StatusSendLock, ref lockTaken);
                if (!lockTaken)
                    return;

                TrimQueue(StatusQueue, "Status");

                var expired = 0;
                while (Ready && !_stopped && StatusQueue.TryPeek(out var item))
                {
                    if (DateTime.UtcNow - item.CreatedUtc > MaxQueuedMessageAge)
                    {
                        StatusQueue.TryDequeue(out _);
                        expired++;
                        continue;
                    }

                    if (!TrySendStatusMessage(item.Text))
                        break;

                    StatusQueue.TryDequeue(out _);
                }

                if (expired > 0)
                    SEDiscordBridgePlugin.Log.Warn($"Dropped {expired} status message(s) older than {MaxQueuedMessageAge.TotalMinutes:0} min that could not be sent");
            }
            finally
            {
                if (lockTaken)
                    Monitor.Exit(StatusSendLock);
            }
        }

        /// <summary>
        /// Sends one status message. Returns false when it should be retried later (network error,
        /// timeout, Discord server error); true when it was sent or failed for good (logged and dropped).
        /// Blocking on purpose: it runs under StatusSendLock (a Monitor, which cannot span an await) on a
        /// thread pool thread, and "Stopped" must be sent before the caller closes the client.
        /// </summary>
        private bool TrySendStatusMessage(string text)
        {
            try
            {
                DiscordChannel chann = _client.GetChannelAsync(ulong.Parse(Plugin.Config.StatusChannelId)).Result;

                // Status messages are routine, so they never give a sound or push notification.
                // Mentions.All keeps the pings an admin wrote in the template (player names are broken).
                botId = SendWithAllowedMentions(chann, text, Mentions.All, silent: true).Result.Author.Id;
                QueuedSendSucceeded();
                return true;
            }
            catch (Exception e)
            {
                // The watchdog stopped this bridge mid-send: the message stays queued for the new bridge.
                if (_stopped)
                    return false;

                // .Result wraps the real error in an AggregateException ("One or more errors occurred").
                var error = (e as AggregateException)?.GetBaseException() ?? e;
                if (IsTransientError(error))
                {
                    QueuedSendFailed(error);
                    return false;
                }

                SEDiscordBridgePlugin.Log.Error($"SendStatusMessage: {error.GetType().Name}: {error.Message}");
                return true;
            }
        }

        /// <summary>Errors that pass when the network or Discord recovers; a retry may succeed.</summary>
        private static bool IsTransientError(Exception e)
        {
            return e is OperationCanceledException // HttpClient timeout (TaskCanceledException)
                || e is HttpRequestException
                || e is System.Net.WebException
                || e is System.Net.Sockets.SocketException
                || e is System.IO.IOException
                || e is DSharpPlus.Exceptions.ServerErrorException
                || e is DSharpPlus.Exceptions.RateLimitException;
        }

        /// <summary>
        /// The "{ts}" placeholder value: local date and time.
        /// </summary>
        private static string Timestamp()
        {
            return TimeZone.CurrentTimeZone.ToLocalTime(DateTime.Now).ToString();
        }

        // One Discord message at a time goes to the game, so messages keep their order while names load.
        private readonly SemaphoreSlim _relayLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// DSharpPlus runs this handler on its gateway receive loop up to the first await, so nothing
        /// here may block: REST calls are awaited and commands run on the thread pool.
        /// </summary>
        private async Task Discord_MessageCreated(DiscordClient discord, MessageCreateEventArgs e)
        {
            // An event already in flight when this bridge was stopped must not reach the game.
            if (_stopped)
                return;

            // Other bots pass only with BotToGame, and never this bot itself. CurrentUser is known from
            // the connection; botId is only set after the first send, so a new client echoed its first message.
            var isOwnMessage = e.Author.Id == discord.CurrentUser?.Id || e.Author.Id == botId;
            if (e.Author.IsBot && (isOwnMessage || !Plugin.Config.BotToGame))
                return;

            if (TryGetCommand(e, out var cmdArgs))
            {
                // Waits for the game thread; commands do not need the order of chat messages.
                _ = Task.Run(() => ExecuteDiscordCommand(e, cmdArgs));
                return;
            }

            await _relayLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // Discord REST calls (names, mentions) stay off the game thread; only the chat send
                // and the faction/player lookups run on it.
                if (Plugin.Config.ChatChannelId.Contains(e.Channel.Id.ToString()))
                    await RelayToGlobalChat(e).ConfigureAwait(false);

                await RelayToFactionChat(e).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SEDiscordBridgePlugin.Log.Error(ex, "Could not relay a Discord message to the game");
            }
            finally
            {
                _relayLock.Release();
            }
        }

        /// <summary>
        /// True when the message is in a command channel and starts with a command prefix;
        /// <paramref name="cmdArgs"/> is the text after the prefix.
        /// </summary>
        private static bool TryGetCommand(MessageCreateEventArgs e, out string cmdArgs)
        {
            cmdArgs = null;

            var commandChannels = Plugin.Config.CommandChannelId;
            if (string.IsNullOrEmpty(commandChannels) || !commandChannels.Contains(e.Channel.Id.ToString()))
                return false;

            // Several prefixes may be configured, separated by spaces; the longest matching one wins,
            // so "!!help" with prefixes "!! !" is "help", not "!help".
            string matchedPrefix = null;
            // RemoveEmptyEntries: a double or trailing space must not create an empty prefix that matches everything.
            foreach (var prefix in Plugin.Config.CommandPrefix.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (e.Message.Content.StartsWith(prefix) && (matchedPrefix == null || prefix.Length > matchedPrefix.Length))
                    matchedPrefix = prefix;
            }

            if (matchedPrefix == null)
                return false;

            cmdArgs = e.Message.Content.Substring(matchedPrefix.Length);
            return true;
        }

        private async Task ExecuteDiscordCommand(MessageCreateEventArgs e, string cmdArgs)
        {
            try
            {
                await ExecuteDiscordCommandCore(e, cmdArgs).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SEDiscordBridgePlugin.Log.Error(ex, $"Discord command '{cmdArgs}' failed");
            }
        }

        private async Task ExecuteDiscordCommandCore(MessageCreateEventArgs e, string cmdArgs)
        {
            var cmd = cmdArgs.Split(' ')[0];

            if (Plugin.Config.CommandPerms.Count > 0 && !await HasCommandPermission(e, cmd).ConfigureAwait(false))
            {
                await SendCmdResponse($"No permission for command: {cmd}", e.Channel, DiscordColor.Red, cmd).ConfigureAwait(false);
                return;
            }

            if (Plugin.Torch.CurrentSession?.State != TorchSessionState.Loaded)
            {
                await SendCmdResponse("Error: Server is not running.", e.Channel, DiscordColor.Red, cmd).ConfigureAwait(false);
                return;
            }

            var manager = Plugin.Torch.CurrentSession.Managers.GetManager<CommandManager>();
            var command = manager.Commands.GetCommand(cmdArgs, out string argText);
            if (command == null)
            {
                await SendCmdResponse($"Command not found: {cmdArgs}", e.Channel, DiscordColor.Red, cmd).ConfigureAwait(false);
                return;
            }

            var splitArgs = Regex.Matches(argText, "(\"[^\"]+\"|\\S+)").Cast<Match>().Select(x => x.ToString().Replace("\"", "")).ToList();
            SEDiscordBridgePlugin.Log.Trace($"Invoking {string.Join(".", command.Path)} for server.");

            var context = new SEDBCommandHandler(Plugin.Torch, command.Plugin, Sync.MyId, argText, splitArgs)
            {
                ResponeChannel = e.Channel
            };
            context.OnResponse += OnCommandResponse;

            // Blocks this thread pool thread, not Discord's receive loop.
            var invokeSuccess = false;
            Plugin.Torch.InvokeBlocking(() => invokeSuccess = command.TryInvoke(context));
            SEDiscordBridgePlugin.Log.Debug($"invokeSuccess {invokeSuccess}");
            if (!invokeSuccess)
                await SendCmdResponse($"Error executing command: {cmdArgs}", e.Channel, DiscordColor.Red, cmd).ConfigureAwait(false);

            SEDiscordBridgePlugin.Log.Info($"Server ran command '{cmdArgs}'");
        }

        private async Task RelayToGlobalChat(MessageCreateEventArgs e)
        {
            var msg = await GetGameText(e.Message).ConfigureAwait(false);
            if (msg.Length == 0)
                return;

            var dSender = Plugin.Config.Format2.Replace("{p}", await GetDiscordSenderName(e).ConfigureAwait(false));
            var font = ResolveFont(Plugin.Config.GlobalColor);
            lastMessage = dSender + msg;

            SEDiscordBridgePlugin.RunOnGameThread(() =>
                Plugin.ChatManager?.SendMessageAsOther(dSender, msg, font),
                "SEDB global chat from Discord");
        }

        /// <summary>
        /// Sends the message to the online members of every faction bound to this channel ("Faction:channelId").
        /// </summary>
        private async Task RelayToFactionChat(MessageCreateEventArgs e)
        {
            var factionNames = Plugin.Config.FactionChannels
                .Select(c => c.Split(':'))
                .Where(p => p.Length > 1 && ulong.TryParse(p[1].Trim(), out var id) && id == e.Channel.Id)
                .Select(p => p[0])
                .ToList();

            if (factionNames.Count == 0)
                return;

            var msg = await GetGameText(e.Message).ConfigureAwait(false);
            if (msg.Length == 0)
                return;

            var dSender = Plugin.Config.FacFormat2.Replace("{p}", await GetDiscordSenderName(e).ConfigureAwait(false));
            var font = ResolveFont(Plugin.Config.FacColor);

            SEDiscordBridgePlugin.RunOnGameThread(() =>
            {
                var manager = Plugin.ChatManager;
                if (manager == null)
                    return;

                var online = new HashSet<long>(MySession.Static.Players.GetOnlinePlayers()
                    .Where(p => p.Identity != null)
                    .Select(p => p.Identity.IdentityId));

                foreach (var factionName in factionNames)
                {
                    IMyFaction fac = MySession.Static.Factions.Factions.Values.FirstOrDefault(f => f.Name.Equals(factionName));
                    if (fac == null)
                        continue;

                    foreach (MyFactionMember member in fac.Members.Values)
                    {
                        if (!online.Contains(member.PlayerId))
                            continue;

                        // Echo guard: set only when something is really sent, else it would replace
                        // the value the global relay set for the same message.
                        lastMessage = dSender + msg;
                        manager.SendMessageAsOther(dSender, msg, font, MySession.Static.Players.TryGetSteamId(member.PlayerId));
                    }
                }
            }, "SEDB faction chat from Discord");
        }

        /// <summary>
        /// The text a Discord message gets in game: the converted content, then a note for each
        /// attachment and sticker, which the game cannot show ("[картинка]", "[файл: name]",
        /// "[стикер: name]"). Empty when there is nothing to show (e.g. a bot's embed only).
        /// </summary>
        private async Task<string> GetGameText(DiscordMessage message)
        {
            var parts = new List<string>();

            var text = (await MentionIDToName(message).ConfigureAwait(false))?.Trim();
            if (!string.IsNullOrEmpty(text))
                parts.Add(text);

            if (message.Attachments != null)
            {
                foreach (var attachment in message.Attachments)
                {
                    var isImage = attachment.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                        ?? attachment.Width.HasValue;
                    parts.Add(isImage ? "[картинка]" : $"[файл: {attachment.FileName}]");
                }
            }

            if (message.Stickers != null)
            {
                foreach (var sticker in message.Stickers)
                    parts.Add($"[стикер: {sticker.Name}]");
            }

            return string.Join(" ", parts);
        }

        /// <summary>
        /// Name shown in game for a Discord author: server name, nickname (UseNicks) or username.
        /// </summary>
        private static async Task<string> GetDiscordSenderName(MessageCreateEventArgs e)
        {
            if (Plugin.Config.AsServer)
                return Plugin.Config.ServerName;

            if (Plugin.Config.UseNicks)
            {
                // In a server channel the author comes with its member data; fetched only when it does not.
                var user = e.Author as DiscordMember ?? await e.Guild.GetMemberAsync(e.Author.Id).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(user.Nickname) ? user.Username : user.Nickname;
            }

            return e.Author.Username;
        }

        /// <summary>
        /// The configured font name if the game knows it, else "White" (a typo used to throw on every message).
        /// </summary>
        private static string ResolveFont(string configured)
        {
            return typeof(MyFontEnum).GetFields().Select(x => x.Name).FirstOrDefault(x => x.Equals(configured)) ?? "White";
        }

        private async Task SendCmdResponse(string response, DiscordChannel chann, DiscordColor color, string command)
        {
            DiscordMessage dms;
            if (Plugin.Config.Embed)
            {
                DiscordEmbed discordEmbed = new DiscordEmbedBuilder
                {
                    Description = response,
                    Color = color,
                    Title = string.IsNullOrEmpty(command) ? null : $"Command: {command}"
                };
                dms = await _client.SendMessageAsync(chann, "", discordEmbed).ConfigureAwait(false);
            }
            else
            {
                // Command output can contain player or grid names; it must never ping anyone.
                dms = await SendWithAllowedMentions(chann, response, Mentions.None).ConfigureAwait(false);
            }

            botId = dms.Author.Id;
            if (Plugin.Config.RemoveResponse > 0)
                _ = DeleteLater(dms, TimeSpan.FromSeconds(Plugin.Config.RemoveResponse));
        }

        private static async Task DeleteLater(DiscordMessage message, TimeSpan delay)
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                await message.DeleteAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Already deleted by someone, or the connection is down.
                SEDiscordBridgePlugin.Log.Debug(e, "Could not delete a command response");
            }
        }

        /// <summary>
        /// An entry in CommandPerms ("id:command" or "id:*") lets the author run the command when
        /// its id is the author's user id or one of the author's role ids. One matching entry is enough.
        /// </summary>
        private static async Task<bool> HasCommandPermission(MessageCreateEventArgs e, string cmd)
        {
            var ids = new HashSet<string> { e.Author.Id.ToString() };

            if (e.Guild != null)
            {
                try
                {
                    var member = e.Author as DiscordMember ?? await e.Guild.GetMemberAsync(e.Author.Id).ConfigureAwait(false);
                    foreach (var role in member.Roles)
                        ids.Add(role.Id.ToString());
                }
                catch (Exception ex)
                {
                    SEDiscordBridgePlugin.Log.Warn(ex, $"Could not read roles of {e.Author.Id}, checking user permissions only.");
                }
            }

            foreach (var entry in Plugin.Config.CommandPerms)
            {
                var sep = entry.IndexOf(':');
                if (sep <= 0)
                    continue;

                var id = entry.Substring(0, sep).Trim();
                var allowedCmd = entry.Substring(sep + 1).Trim();

                if (ids.Contains(id) && (allowedCmd == "*" || string.Equals(allowedCmd, cmd, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Sends a message that may ping only the listed mentions. An empty list pings nobody,
        /// whatever the text contains (raw "@everyone", "&lt;@id&gt;", "&lt;@&amp;id&gt;").
        /// </summary>
        /// <param name="silent">Send like "@silent": the message shows up, but gives no sound or push notification.</param>
        private static Task<DiscordMessage> SendWithAllowedMentions(DiscordChannel chann, string content, IEnumerable<IMention> allowedMentions, bool silent = false)
        {
            var builder = new DiscordMessageBuilder()
                .WithContent(content)
                .WithAllowedMentions(allowedMentions);
            if (silent)
                builder.SuppressNotifications();
            return builder.SendAsync(chann);
        }

        private const string SubtextPrefix = "-# ";
        private const int MaxMessageLength = 2000;

        /// <summary>
        /// Discord subtext ("-# ", small grey text) works per line and only at the line start. When a
        /// format starts with it, leading spaces are dropped and every non-empty line of a multi-line
        /// message gets the prefix too. The text is left as it is when it has a code block (a prefixed
        /// ``` line no longer opens or closes the block) or when the prefixes would push it over
        /// Discord's length limit.
        /// </summary>
        private static string ExtendSubtextToAllLines(string format, string text)
        {
            if (!format.TrimStart().StartsWith(SubtextPrefix, StringComparison.Ordinal) || text.Contains("```"))
                return text;

            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();
                if (line.Length > 0)
                    lines[i] = line.StartsWith(SubtextPrefix, StringComparison.Ordinal) ? line : SubtextPrefix + line;
            }

            var result = string.Join("\n", lines);
            return result.Length <= MaxMessageLength ? result : text;
        }

        /// <summary>
        /// Inserts a zero-width space after every '@' so that untrusted text cannot form a mention.
        /// </summary>
        private static string BreakMentions(string text)
        {
            return text?.Replace("@", "@\u200B");
        }

        /// <summary>
        /// Same comparison as the old string.Compare(a, b, true) == 0: culture-aware, case-insensitive.
        /// </summary>
        private static bool EqualsIgnoreCase(string a, string b)
        {
            return string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);
        }

        /// <summary>
        /// Turns "@Name", "@Role" and ":emoji:" written in game into Discord mentions and emoji.
        /// </summary>
        /// <param name="allowedMentions">Receives the mentions this conversion created; only these may ping.</param>
        private static async Task<string> MentionNameToID(string msg, DiscordChannel chann, ICollection<IMention> allowedMentions)
        {
            try
            {
                var parts = msg.Split(' ');
                foreach (string part in parts)
                {
                    if (part.Length > 2)
                    {
                        if (part.StartsWith("@"))
                        {
                            string name = Regex.Replace(part.Substring(1), @"[,#]", "");

                            // With duplicate role names the last one wins, as before. The role is always shown
                            // as a mention, but pings only when "Allow anyone to @mention this role" is on:
                            // a bot with Mention Everyone could otherwise let any player ping e.g. Admin.
                            var roleToMention = chann.Guild.Roles.Values.LastOrDefault(r => r.Name == name);
                            if (roleToMention != null)
                            {
                                msg = msg.Replace(part, roleToMention.Mention);
                                if (roleToMention.IsMentionable)
                                    allowedMentions.Add(new RoleMention(roleToMention.Id));
                                continue;
                            }

                            if (EqualsIgnoreCase(name, "everyone") || EqualsIgnoreCase(name, "here"))
                            {
                                if (Plugin.Config.MentEveryone)
                                    allowedMentions.Add(EveryoneMention.All);
                                else
                                    msg = msg.Replace(part, part.Substring(1));
                                continue;
                            }

                            if (!Plugin.Config.MentOthers)
                                continue;

                            try
                            {
                                var members = await chann.Guild.GetAllMembersAsync().ConfigureAwait(false);

                                var member = members.FirstOrDefault(u => EqualsIgnoreCase(u.Nickname, name))
                                    ?? members.FirstOrDefault(u => EqualsIgnoreCase(u.Username, name));
                                if (member != null)
                                {
                                    msg = msg.Replace(part, $"<@{member.Id}>");
                                    allowedMentions.Add(new UserMention(member.Id));
                                    continue;
                                }
                            }
                            catch (Exception e)
                            {
                                SEDiscordBridgePlugin.Log.Warn(e, "Error on convert a member id to name on mention other players.");
                                continue;
                            }
                        }

                        if (part.StartsWith(":") && part.EndsWith(":"))
                        {
                            var emoji = chann.Guild.Emojis.FirstOrDefault(e => EqualsIgnoreCase(e.Value.GetDiscordName(), part));
                            if (emoji.Value != null)
                                msg = msg.Replace(part, $"<{part}{emoji.Key}>");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                SEDiscordBridgePlugin.Log.Warn(e, "Error on convert a member id to name on mention other players.");
            }
            return msg;
        }

        // Discord markup that the game would show as it is: <@id> and <@!id> (user), <@&id> (role),
        // <#id> (channel), <:name:id> and <a:name:id> (custom emoji), <t:unix> and <t:unix:style> (time).
        private static readonly Regex DiscordMarkupRegex = new Regex(
            @"<(?:(?<kind>@!?|@&|#)(?<id>\d+)|a?:(?<emoji>\w+):\d+|t:(?<time>-?\d+)(?::[tTdDfFR])?)>",
            RegexOptions.Compiled);

        /// <summary>
        /// The message text as the game shows it: mentions become "@name", "@role" and "#channel",
        /// custom emoji ":name:", timestamps the server's local time. Names come from the message and
        /// the cache; a member is fetched only for a nickname the cache does not have. Unknown ids stay as they are.
        /// </summary>
        private static async Task<string> MentionIDToName(DiscordMessage ddMsg)
        {
            var msg = ddMsg.Content;
            if (string.IsNullOrEmpty(msg) || msg.IndexOf('<') < 0)
                return msg;

            // Resolved first (a nickname may need a REST call), then replaced in one pass.
            var guild = ddMsg.Channel?.Guild;
            var replacements = new Dictionary<string, string>();
            foreach (Match m in DiscordMarkupRegex.Matches(msg))
            {
                if (!replacements.ContainsKey(m.Value))
                    replacements[m.Value] = await ResolveMarkup(ddMsg, guild, m).ConfigureAwait(false);
            }

            return DiscordMarkupRegex.Replace(msg, m => replacements[m.Value]);
        }

        /// <summary>Game text for one piece of Discord markup; the markup itself when it cannot be resolved.</summary>
        private static async Task<string> ResolveMarkup(DiscordMessage ddMsg, DiscordGuild guild, Match m)
        {
            try
            {
                if (m.Groups["emoji"].Success)
                    return $":{m.Groups["emoji"].Value}:";

                if (m.Groups["time"].Success)
                    return DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups["time"].Value)).LocalDateTime.ToString("dd.MM.yyyy HH:mm");

                var id = ulong.Parse(m.Groups["id"].Value);
                switch (m.Groups["kind"].Value)
                {
                    case "@&":
                        var role = guild?.GetRole(id);
                        return role != null ? "@" + role.Name : m.Value;
                    case "#":
                        var channel = guild?.GetChannel(id);
                        return channel != null ? "#" + channel.Name : m.Value;
                    default:
                        var name = await GetMentionedUserName(ddMsg, guild, id).ConfigureAwait(false);
                        return name != null ? "@" + name : m.Value;
                }
            }
            catch (Exception e)
            {
                // A deleted user or role, an id out of range: the markup stays, the message still goes.
                SEDiscordBridgePlugin.Log.Debug(e, $"Could not resolve {m.Value}");
                return m.Value;
            }
        }

        /// <summary>
        /// Name of a mentioned user, by the same rule as the sender's name: with UseNicks the server
        /// nickname, else (or without one) the username. Null when the user is unknown.
        /// </summary>
        private static async Task<string> GetMentionedUserName(DiscordMessage ddMsg, DiscordGuild guild, ulong id)
        {
            DiscordMember member = null;
            if (guild != null && guild.Members.TryGetValue(id, out var cached))
                member = cached;

            var user = (DiscordUser)member ?? ddMsg.MentionedUsers?.FirstOrDefault(u => u.Id == id);
            member ??= user as DiscordMember;

            if (Plugin.Config.UseNicks && member == null && guild != null)
            {
                try
                {
                    member = await guild.GetMemberAsync(id).ConfigureAwait(false);
                }
                catch (Exception e) when (user != null)
                {
                    // Left the server: the username from the message will do.
                    SEDiscordBridgePlugin.Log.Debug(e, $"Could not fetch member {id}");
                }
            }

            if (Plugin.Config.UseNicks && !string.IsNullOrWhiteSpace(member?.Nickname))
                return member.Nickname;

            return (member ?? user)?.Username;
        }

        // Responses of commands go out one batch at a time, in order.
        private readonly SemaphoreSlim _commandOutputLock = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Raised by SEDBCommandHandler on a thread pool thread with a batch of command output;
        /// returns at once, the sending is awaited in SendCommandOutput.
        /// </summary>
        private void OnCommandResponse(DiscordChannel channel, string message, string sender = "Server", string font = "White")
        {
            _ = SendCommandOutput(channel, message);
        }

        private async Task SendCommandOutput(DiscordChannel channel, string message)
        {
            await _commandOutputLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await SendCommandOutputCore(channel, message).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SEDiscordBridgePlugin.Log.Error(e, "Could not send the command response to Discord");
            }
            finally
            {
                _commandOutputLock.Release();
            }
        }

        private async Task SendCommandOutputCore(DiscordChannel channel, string message)
        {
            SEDiscordBridgePlugin.Log.Debug($"response length {message.Length}");
            if (message.Length > 0)
            {
                message = message.Replace("_", "\\_")
                    .Replace("*", "\\*")
                    .Replace("~", "\\~");
                if (Plugin.Config.StripGPS)
                    message = Regex.Replace(message, @"@\ ?[0-9E+.-]+,[0-9E+.-]+,[0-9E+.-]+", "", RegexOptions.Multiline);

                const int chunkSize = 2000 - 1; // Discord's 2000-character limit, minus one to be safe

                // Split at the last line break of each chunk; cut at the limit when there is none.
                var index = 0;
                while (index < message.Length)
                {
                    if (message.Length - index <= chunkSize)
                    {
                        await SendCmdResponse(message.Substring(index), channel, DiscordColor.Green, null).ConfigureAwait(false);
                        break;
                    }

                    var chunk = message.Substring(index, chunkSize);
                    var newLineIndex = chunk.LastIndexOf('\n');
                    if (newLineIndex <= 0)
                    {
                        await SendCmdResponse(chunk, channel, DiscordColor.Green, null).ConfigureAwait(false);
                        index += chunkSize;
                    }
                    else
                    {
                        await SendCmdResponse(chunk.Substring(0, newLineIndex), channel, DiscordColor.Green, null).ConfigureAwait(false);
                        index += newLineIndex + 1;
                    }
                }
            }
        }
    }
}