using NLog;
using DSharpPlus.Entities;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Gui;
using Sandbox.Game.World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Controls;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Plugins;
using Torch.API.Session;
using Torch.Managers;
using Torch.Managers.ChatManager;
using Torch.Server;
using Torch.Session;
using Timer = System.Timers.Timer;

namespace SEDiscordBridge
{
    public sealed class SEDiscordBridgePlugin : TorchPluginBase, IWpfPlugin
    {
        public SEDBConfig Config => _config?.Data;

        public Persistent<SEDBConfig> _config;

        public DiscordBridge DDBridge;

        public bool IsRestart { get; set; } = false;

        public MethodInfo InjectDiscordIDMethod = null;

        private UserControl _control;
        private TorchSessionManager _sessionManager;
        private ChatManagerServer _chatmanager;
        public IChatManagerServer ChatManager => _chatmanager ?? (Torch.CurrentSession?.Managers?.GetManager<IChatManagerServer>());
        private IMultiplayerManagerBase _multibase;
        private readonly List<PendingChatMessage> _uniqueMessages = new List<PendingChatMessage>();
        private Timer _timer;
        public bool DEBUG = false;
        private TorchServer torchServer;

        // Steam ids that joined and whose character has not spawned yet ("Join" message pending).
        private readonly HashSet<ulong> _connecting = new HashSet<ulong>();

        private static readonly Regex UptimeRegex = new Regex(@"{uptime@(.*?)}");

        // Guards creating, replacing and dropping DDBridge (load/unload vs. the timer's watchdog).
        private readonly object _bridgeLock = new object();

        public static readonly Logger Log = LogManager.GetCurrentClassLogger();
        public static SEDiscordBridgePlugin Static { get; private set; }

        /// <inheritdoc />
        public UserControl GetControl() => _control ??= new SEDBControl(this);

        public void Save() => _config?.Save();

        /// <inheritdoc />
        public override void Init(ITorchBase torch)
        {
            base.Init(torch);
            torchServer = (TorchServer)torch;
            Static = this;
            //Init config
            InitConfig();

            // Subscribed once for the plugin's lifetime: UnloadSEDB runs on every session unload,
            // and if it unsubscribed, a Stop -> Start in the same process would never load the bridge again.
            _sessionManager = Torch.Managers.GetManager<TorchSessionManager>();
            if (_sessionManager == null)
                Log.Warn("No session manager loaded!");
            else
                _sessionManager.SessionStateChanged += SessionChanged;

            //pre-load
            if (Config.Enabled) LoadSEDB();
        }

        /// <summary>
        /// Runs an action on the game thread. Game state (MySession, factions, chat sending) must not be
        /// touched from Discord or thread pool threads. Does nothing unless a session is loaded.
        /// </summary>
        public static void RunOnGameThread(Action action, string what)
        {
            var torch = Static?.Torch;
            if (torch?.CurrentSession?.State != TorchSessionState.Loaded)
                return;

            // InvokeAsync catches the action's exception into the task; log it instead of losing it.
            torch.InvokeAsync(action, what).ContinueWith(
                t => Log.Error(t.Exception, $"{what} failed"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        public void InitConfig()
        {
            try
            {
                _config = Persistent<SEDBConfig>.Load(Path.Combine(StoragePath, "SEDiscordBridge.cfg"));
            }
            catch (Exception e)
            {
                Log.Warn(e);
            }

            if (_config?.Data == null)
                _config = new Persistent<SEDBConfig>(Path.Combine(StoragePath, "SEDiscordBridge.cfg"), new SEDBConfig());
        }

        /// <summary>
        /// A chat message plus the game state it needs, read on the game thread where the message arrives.
        /// </summary>
        private sealed class PendingChatMessage
        {
            public TorchChatMessage Msg;
            public bool Muted;
            public string FactionName;
        }

        private void MessageReceived(TorchChatMessage msg, ref bool consumed)
        {
            // Raised on the game thread: read game state here, not later on a thread pool thread.
            var pending = new PendingChatMessage { Msg = msg };
            try
            {
                pending.Muted = msg.AuthorSteamId != null && ChatManager != null && ChatManager.MutedUsers.Contains((ulong)msg.AuthorSteamId);
                if (msg.Channel == ChatChannel.Faction)
                    pending.FactionName = MySession.Static?.Factions.TryGetFactionById(msg.Target)?.Name;
            }
            catch (Exception e)
            {
                Log.Error(e, "Could not read chat message state");
                return;
            }

            _ = Task.Run(async () =>
            {
                lock (_uniqueMessages)
                {
                    if (_uniqueMessages.Any(message => Equals(message.Msg.Message, msg.Message) && Equals(message.Msg.Author, msg.Author)))
                    {
                        return;
                    }
                    _uniqueMessages.Add(pending);
                }

                await Task.Delay(1000);

                lock (_uniqueMessages)
                {
                    _uniqueMessages.ForEach(SendAsync);
                    _uniqueMessages.Clear();
                }
            });
        }

        private async void SendAsync(PendingChatMessage pending)
        {
            var msg = pending.Msg;
            try
            {
                if (!Config.Enabled) return;

                if (!Config.GoodBotToDiscord && msg.Author == "Good.bot")
                {
                    if (DEBUG)
                        Log.Info("Message Received from Good.bot! Not sending it...");

                    return;
                }

                if (msg.AuthorSteamId != null && !pending.Muted)
                {
                    if (DEBUG)
                        Log.Info($"Recieved messages with valid SID {msg.Author} | {msg.Message} | {msg.Target} | {msg.AuthorSteamId}");

                    switch (msg.Channel)
                    {
                        case ChatChannel.Global:
                        case ChatChannel.GlobalScripted:
                            await DDBridge.SendChatMessage(msg.Author, msg.Message);
                            break;
                        case ChatChannel.Faction:
                            // Real Steam ids start with 7; others are not players.
                            if (msg.AuthorSteamId.ToString().StartsWith("7") && pending.FactionName != null)
                                DDBridge.SendFacChatMessage(msg.Author, msg.Message, pending.FactionName);
                            break;
                    }
                }
                else if (Config.ServerToDiscord && msg.Channel == ChatChannel.Global && !msg.Message.StartsWith(Config.CommandPrefix) && msg.Target == 0)
                {
                    if (DEBUG)
                        Log.Info($"Recieved messages with no SID {msg.Author} | {msg.Message} | {msg.Target}");

                    await DDBridge.SendChatMessage(msg.Author, msg.Message, fromServer: true);
                }
            }
            catch (Exception e)
            {
                Log.Fatal(e);
            }
        }

        public void SessionChanged(ITorchSession session, TorchSessionState state)
        {
            if (!Config.Enabled) return;

            switch (state)
            {
                case TorchSessionState.Loaded:
                    LoadSEDB();
                    // Without PreLoad the bot only starts connecting now; the message waits for Ready.
                    DDBridge?.SendStatusMessageWhenReady(Config.Started);
                    break;

                case TorchSessionState.Unloading:
                    var message = IsRestart ? Config.Restarted : Config.Stopped;
                    if (message.Length > 0)
                        DDBridge?.SendStatusMessage(null, message);
                    break;

                case TorchSessionState.Unloaded:
                    UnloadSEDB();
                    break;
            }
        }

        public void UnloadSEDB()
        {
            // Under the same lock as the watchdog's rebuild, so a tick that is already running cannot
            // bring a bridge back after this point.
            lock (_bridgeLock)
            {
                if (DDBridge != null)
                {
                    Log.Info("Unloading Discord Bridge!");
                    DDBridge.StopDiscord();
                    DDBridge = null;
                    Log.Info("Discord Bridge Unloaded!");
                }
            }
            DetachSessionHandlers();
        }

        /// <summary>
        /// Finds Essentials' InsertDiscordID method (LoadRanks).
        /// </summary>
        public void ReflectEssentials()
        {
            var essentialsId = new Guid("cbfdd6ab-4cda-4544-a201-f73efa3d46c0");
            var pluginManager = Torch.Managers.GetManager<PluginManager>();

            if (!pluginManager.Plugins.TryGetValue(essentialsId, out ITorchPlugin essentials))
            {
                Log.Info("Essentials Plugin not found! ");
                return;
            }

            try
            {
                foreach (var method in essentials.GetType().GetMethods())
                {
                    if (method.Name == "InsertDiscordID")
                        InjectDiscordIDMethod = method;
                }
            }
            catch (Exception e)
            {
                Log.Warn(e, "failure");
            }
        }

        /// <summary>
        /// Role id → role name of the user in every guild the bot is in.
        /// </summary>
        public Dictionary<ulong, string> GetRoles(ulong userID)
        {
            var roleData = new Dictionary<ulong, string>();
            foreach (var guildId in DiscordBridge.Discord.Guilds.Keys)
            {
                var guild = DiscordBridge.Discord.GetGuildAsync(guildId).Result;
                foreach (var role in guild.GetMemberAsync(userID).Result.Roles)
                    roleData.Add(role.Id, role.Name);
            }
            return roleData;
        }

        public void LoadSEDB()
        {
            lock (_bridgeLock)
            {
                if (DDBridge == null)
                    DDBridge = new DiscordBridge(this);
            }

            if (Config.LoadRanks)
                ReflectEssentials();

            if (Config.BotToken.Length <= 0)
            {
                Log.Error("No BOT token set, plugin will not work at all! Add your bot TOKEN, save and restart torch.");
                return;
            }

            if (Torch.CurrentSession != null)
            {
                if (_multibase == null)
                {
                    _multibase = Torch.CurrentSession.Managers.GetManager<IMultiplayerManagerBase>();

                    if (_multibase == null)
                        Log.Warn("No join/leave manager loaded!");
                    else
                    {
                        _multibase.PlayerJoined += Multibase_PlayerJoined;
                        _multibase.PlayerLeft += Multibase_PlayerLeft;
                        MyEntities.OnEntityAdd += MyEntities_OnEntityAdd;
                    }
                }

                if (_chatmanager == null)
                {
                    _chatmanager = Torch.CurrentSession.Managers.GetManager<ChatManagerServer>();
                    if (_chatmanager == null)
                        Log.Warn("No chat manager loaded!");
                    else
                        _chatmanager.MessageRecieved += MessageReceived;
                }
                InitPost();
            }
            else if (Config.PreLoad)
                InitPost();

            Log.Info("Discord Bridge loaded!");
        }

        /// <summary>
        /// Runs once the session is loaded, or at plugin load with PreLoad ("Load Bot before server start"):
        /// connects the bot and starts the timer. The timer always runs for the reconnect watchdog;
        /// the bot status and the sim-speed warning in it only with UseStatus.
        /// </summary>
        private void InitPost()
        {
            DDBridge?.Connect();
            StartTimer();
        }

        public void StartTimer()
        {
            if (_timer != null) StopTimer();

            _timer = new Timer(Config.StatusInterval);
            _timer.Elapsed += Timer_Elapsed;
            _timer.Enabled = true;
        }

        public void StopTimer()
        {
            if (_timer != null)
            {
                _timer.Elapsed -= Timer_Elapsed;
                _timer.Enabled = false;
                _timer.Dispose();
                _timer = null;
            }
        }

        // Timer_Elapsed state: sim-speed warning tick counter, uptime start, watchdog timestamps.
        private int i = 0;
        private DateTime timerStart = new DateTime(0);
        private DateTime? _offlineSince;
        private DateTime? _zeroPingSince;
        private int _tickRunning = 0;

        // Watchdog limits in time, not timer ticks: StatusInterval is a status setting and may be large.
        private static readonly TimeSpan OfflineLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ZeroPingLimit = TimeSpan.FromSeconds(15);

        private void Timer_Elapsed(object sender, ElapsedEventArgs e)
        {
            // System.Timers.Timer starts a new tick even if the previous one is still running.
            if (Interlocked.Exchange(ref _tickRunning, 1) != 0)
                return;

            try
            {
                OnTimerTick(e);
            }
            finally
            {
                Volatile.Write(ref _tickRunning, 0);
            }
        }

        private void OnTimerTick(ElapsedEventArgs e)
        {
            var bridge = DDBridge;
            if (!Config.Enabled || bridge == null) return;

            if (CheckDiscordConnection(bridge))
                return;

            // Retries status messages left by a network error while the gateway stayed connected.
            if (bridge.Ready && DiscordBridge.HasQueuedStatusMessages)
                Task.Run(() => bridge.FlushStatusMessages(wait: false));

            if (!Config.UseStatus)
                return;

            if (Torch.CurrentSession == null || torchServer.SimulationRatio <= 0f)
                bridge.SendStatus(Config.StatusPre, UserStatus.DoNotDisturb);
            else
            {
                if (timerStart.Ticks == 0) timerStart = e.SignalTime;

                string status = Config.Status;
                DateTime upTime = new DateTime(e.SignalTime.Subtract(timerStart).Ticks);

                // Every {uptime@...} takes the format of the first one.
                var match = UptimeRegex.Match(status);
                if (match.Success)
                    status = UptimeRegex.Replace(status, upTime.ToString(match.Groups[1].Value));

                var playersCount = MySession.Static.Players.GetOnlinePlayers().Count(p => p.IsRealPlayer);

                status = status
                    .Replace("{p}", playersCount.ToString())
                    .Replace("{mp}", MySession.Static.MaxPlayers.ToString())
                    .Replace("{mc}", MySession.Static.Mods.Count.ToString())
                    .Replace("{ss}", torchServer.SimulationRatio.ToString("0.00"));
                bridge.SendStatus(status, playersCount > 0 ? UserStatus.Online : UserStatus.Idle);

                if (Config.SimPing)
                {
                    if (torchServer.SimulationRatio < Config.SimThresh)
                    {
                        //condition
                        if (i == DiscordBridge.MinIncrement && DiscordBridge.Locked != 1 && playersCount > 0)
                        {
                            Task.Run(() => bridge.SendSimMessage(Config.SimMessage));
                            i = 0;
                            DiscordBridge.Locked = 1;
                            DiscordBridge.FirstWarning = 1;
                            DiscordBridge.CooldownNeutral = 0;
                            Log.Warn("Simulation warning sent!");
                        }

                        if (DiscordBridge.FirstWarning == 1 && DiscordBridge.CooldownNeutral.ToString("00") == "60" && playersCount > 0)
                        {
                            Task.Run(() => bridge.SendSimMessage(Config.SimMessage));
                            Log.Warn("Simulation warning sent!");
                            DiscordBridge.CooldownNeutral = 0;
                            i = 0;

                        }

                        DiscordBridge.CooldownNeutral += (60 / DiscordBridge.Factor);
                        i++;
                    }
                    else
                    {
                        //reset counter whenever Sim speed warning threshold is not met meaning that sim speed has to stay below
                        //the set threshold for a consecutive minuete to trigger warning
                        i = 0;
                        DiscordBridge.CooldownNeutral = 0;
                    }
                }
            }
        }

        /// <summary>
        /// Watchdog, last resort only: DSharpPlus reconnects by itself, but not after a zombie connection
        /// (it closes with 4001 and stops). The client is rebuilt right after a zombie, after 2 minutes
        /// offline, or after 15 seconds connected with no heartbeat acknowledged (ping 0).
        /// Returns true when the client was rebuilt.
        /// </summary>
        private bool CheckDiscordConnection(DiscordBridge bridge)
        {
            // Not connecting yet (session not loaded and no PreLoad), or a bad token: nothing to watch.
            if (!bridge.ConnectStarted || bridge.AuthFailed)
                return false;

            if (bridge.IsZombie)
                return RecreateDiscordClient(bridge, "the connection is a zombie");

            var now = DateTime.UtcNow;

            if (!bridge.Ready)
            {
                _zeroPingSince = null;
                _offlineSince ??= now;
                var offline = now - _offlineSince.Value;
                if (offline >= OfflineLimit)
                    return RecreateDiscordClient(bridge, $"not connected for {offline.TotalSeconds:0} s");
                return false;
            }

            _offlineSince = null;

            // DSharpPlus sends the first heartbeat on connect, so ping 0 right after Ready is only the moment
            // before its acknowledgement; ping 0 that lasts means heartbeats are not answered.
            if (bridge.Ping == 0)
            {
                _zeroPingSince ??= now;
                if (now - _zeroPingSince.Value >= ZeroPingLimit)
                    return RecreateDiscordClient(bridge, "no heartbeat acknowledged (ping 0)");
            }
            else
                _zeroPingSince = null;

            return false;
        }

        private bool RecreateDiscordClient(DiscordBridge oldBridge, string reason)
        {
            lock (_bridgeLock)
            {
                // The session may have been unloaded, or the bridge replaced, since this tick read it.
                if (DDBridge != oldBridge)
                    return false;

                Log.Warn($"Recreating the Discord client: {reason}");
                _offlineSince = null;
                _zeroPingSince = null;

                // A status message still waiting for Ready (e.g. "Started") moves to the new client.
                var pendingStatus = oldBridge.TakePendingStatusMessage();

                oldBridge.StopDiscord();
                var bridge = new DiscordBridge(this);
                DDBridge = bridge;
                bridge.Connect();
                bridge.SendStatusMessageWhenReady(pendingStatus);
            }
            return true;
        }

        private void Multibase_PlayerLeft(IPlayer obj)
        {
            if (!Config.Enabled) return;

            lock (_connecting)
                _connecting.Remove(obj.SteamId);

            // Names like "[...]" are not announced.
            var isPlaceholderName = obj.Name.StartsWith("[") && obj.Name.EndsWith("]") && obj.Name.Contains("...");
            if (Config.Leave.Length > 0 && !isPlaceholderName)
                Task.Run(() => DDBridge?.SendStatusMessage(obj.Name, Config.Leave, obj));
        }

        private void Multibase_PlayerJoined(IPlayer obj)
        {
            if (!Config.Enabled) return;

            lock (_connecting)
                _connecting.Add(obj.SteamId);

            if (Config.Connect.Length > 0)
                Task.Run(() => DDBridge?.SendStatusMessage(obj.Name, Config.Connect, obj));
        }

        private void MyEntities_OnEntityAdd(VRage.Game.Entity.MyEntity obj)
        {
            if (!Config.Enabled || Config.Join.Length == 0 || !(obj is MyCharacter character))
                return;

            // Bots and wildlife spawn characters all the time; skip them while nobody is connecting.
            lock (_connecting)
            {
                if (_connecting.Count == 0)
                    return;
            }

            // The character gets its controlling player a moment after it is added. Wait without
            // blocking a thread, then read the character on the game thread.
            Task.Delay(1000).ContinueWith(_ => RunOnGameThread(() =>
            {
                if (character.Closed || !character.IsPlayer)
                    return;

                bool wasConnecting;
                lock (_connecting)
                    wasConnecting = _connecting.Remove(character.ControlSteamId);
                if (!wasConnecting)
                    return;

                var name = character.DisplayName;
                Task.Run(() => DDBridge?.SendStatusMessage(name, Config.Join));
            }, "SEDB join message"));
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            DetachSessionHandlers();

            if (_sessionManager != null)
                _sessionManager.SessionStateChanged -= SessionChanged;

            _sessionManager = null;
        }

        /// <summary>
        /// Drops the per-session subscriptions and the status timer. The session state subscription stays.
        /// </summary>
        private void DetachSessionHandlers()
        {
            if (_multibase != null)
            {
                _multibase.PlayerJoined -= Multibase_PlayerJoined;
                MyEntities.OnEntityAdd -= MyEntities_OnEntityAdd;
                _multibase.PlayerLeft -= Multibase_PlayerLeft;
            }
            _multibase = null;

            if (_chatmanager != null)
                _chatmanager.MessageRecieved -= MessageReceived;

            _chatmanager = null;

            // A player who joined but never spawned may get no PlayerLeft before the session ends;
            // a stale id would keep the bot-spawn shortcut in MyEntities_OnEntityAdd from working.
            lock (_connecting)
                _connecting.Clear();

            StopTimer();
        }
    }
}
