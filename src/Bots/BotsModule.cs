using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;            // Stopwatch (per-pump timing diagnostic)
using System.Text;                    // StringBuilder (staleness histogram report)
using Microsoft.Extensions.ObjectPool;
using QS.Networking.Protocols.Common; // ID
using QS.Networking.Protocols.Game;   // WeaponTypes (the bot AI's fire decision)
using QS.Physics.Legacy;              // ReplayController, PhysicsCommand, CommandKind, EventKind, EventSink
using QS.Physics.Legacy.Structs;      // ShipState
using QS.Bots;                        // IBotBrain, BotDecision, BotContext, BotSkills (now in QS.Bots)
using QS.Bots.Ai;                     // BotProfile, BallView, Perception
using QS.Bots.Ai.PowerBall;           // BallWatch
using QS.Bots.Brains;                 // OrbitBrain, CombatBrain, BallBrain, StraightBrain
using QS.Navigation;                  // INavigation, GridNavigation, NavAgent, NavStats, NavGeometry
using SS.Core;
using SS.Core.ComponentAdvisors;      // IPlayerPositionAdvisor
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;
using SS.Core.Map;                                     // TileCoordinates
using QS.Networking.Protocols.Game.Enums;              // TileTypes (DIAG tile dump)
using BallState = SS.Core.ComponentInterfaces.BallState; // server ball state (enum)
using SimBall = QS.Physics.Legacy.Structs.BallState;     // sim ball entity (struct)

namespace SS.Bots
{
    /// <summary>
    /// Server-side AI players ("bots"), driven by the QS physics engine.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each attached arena gets its own authoritative <see cref="ReplayController"/> world. The heartbeat
    /// runs on the <b>arena's own thread</b> via <see cref="IArenaTimer"/> (not the mainloop), which is
    /// where the arena's game state — including <see cref="IBalls"/>, which asserts it — must be touched.
    /// The arena's thread is the single writer of all bot state (the world, nav, and bot list), so the
    /// heartbeat needs no locks. The data flow is:
    /// </para>
    /// <list type="number">
    ///   <item>Real players' position packets arrive on <see cref="PlayerPositionPacketCallback"/>
    ///         (which fires on the mainloop, or the arena thread when packets are handled there) and are
    ///         copied into a lock-free queue. The heartbeat drains them into the world at the top of each
    ///         tick, so the simulation — and every bot — has full knowledge of the arena.</item>
    ///   <item>On a 10 Hz arena timer: each bot's <see cref="IBotBrain"/> decides, its intent is turned
    ///         into physics commands, the world is stepped, and combat is resolved from the engine's event
    ///         stream (the physics engine — not the server — is authoritative for weapons and damage).</item>
    ///   <item>Each bot's resulting motion is broadcast to real clients through
    ///         <see cref="IGame.FakePosition"/>, exactly like a human player's movement.</item>
    /// </list>
    /// <para>
    /// Because bot state has a single writer (the arena thread), the admin commands that create or remove
    /// bots do the player-lifecycle work on their own thread but route the simulation/bot-list mutations
    /// onto the arena thread with <see cref="IArenaLoop.QueueArenaWorkItem{TState}"/>.
    /// </para>
    /// <para>
    /// Attach it per-arena with the <c>Modules:AttachModules</c> setting in arena.conf. Nothing
    /// simulates until <see cref="IPhysicsWorldProvider"/> can build a configured world for the
    /// arena — see that interface and README.md for the remaining bridge work.
    /// </para>
    /// </remarks>
    [ModuleInfo("Server-side AI players (bots) driven by the QS physics engine.")]
    public sealed partial class BotsModule : IModule, IArenaAttachableModule, IBotTurrets
    {
        private readonly IArenaManager _arenaManager;
        private readonly IMainloop _mainloop;
        private readonly IFake _fake;
        private readonly IGame _game;
        private readonly IArenaTimer _arenaTimer;
        private readonly IArenaLoop _arenaLoop;
        private readonly ILogManager _logManager;
        private readonly ICommandManager _commandManager;
        private readonly IChat _chat;
        private readonly IMapData _mapData;
        private readonly IClientSettings _clientSettings;
        private readonly IConfigManager _configManager;
        private readonly IPlayerData _playerData;

        private IPhysicsWorldProvider _worldProvider = null!;
        private readonly LearnedModels _models;
        private ArenaDataKey<ArenaData> _adKey;
        private InterfaceRegistrationToken<IBotTurrets>? _iBotTurretsToken;

        /// <summary>Every live turret, for <see cref="IBotTurrets"/> calls from any thread. Added when the fake player is
        /// made, removed with the bot (<see cref="RemoveBot"/>) or when its spawn fails.</summary>
        private readonly ConcurrentDictionary<Player, TurretState> _turrets = new();

        // The zone's door and green seeds (see SyncSeeds). Optional: a zone that does not load the Security
        // module sends its clients no seeds either, so there is nothing to agree with.
        private ISecuritySeedSync? _seedSync;

        /// <summary>The seeds the Security module last gave every client, and the moment they took effect.
        /// Replaced whole (never changed in place) by <see cref="Callback_SecuritySeedChanged"/> on the
        /// mainloop thread and read by each arena's pump on its own thread — hence volatile, and hence a
        /// class: a reader sees either the old set or the new one, never a mix.</summary>
        private volatile ZoneSeeds? _seeds;

        private sealed class ZoneSeeds(uint green, uint door, ServerTick timestamp)
        {
            public readonly uint Green = green;
            public readonly uint Door = door;
            public readonly ServerTick Timestamp = timestamp;
        }

        /// <summary>Milliseconds per physics tick (the sim's internal fixed timestep). 100 ticks/sec.</summary>
        private const int MsPerSimTick = 10;

        // ---- Default cadences (ms). All configurable per arena under the [Bots] section. ----
        // The three are DECOUPLED (see ArenaTimer_Pump): the sim-pump advances physics + drains real-player
        // packets often (so rewind staleness ≈ the pump interval, not 100 ms); Think runs the AI less often;
        // Send broadcasts bot positions at a human-client-like rate so bots don't look laggy.
        /// <summary>Default sim-pump cadence (ms): how often physics advances and real-player packets are
        /// drained. Smaller ⇒ shallower rewinds + more responsive, at more per-pump overhead. Rounded to a
        /// multiple of <see cref="MsPerSimTick"/>.</summary>
        private const int DefaultSimPumpMs = 20;
        /// <summary>Default AI cadence (ms): how often each bot re-decides. 10 Hz like a human's effective rate.</summary>
        private const int DefaultThinkMs = 100;
        /// <summary>Default position-send cadence (ms): how often a bot's position is broadcast. A human client
        /// sends ~10-20 ms while active; fires are sent immediately regardless of this.</summary>
        private const int DefaultSendMs = 20;
        /// <summary>Fallback lane shape (ticks) used only when <c>Bots:RewindLanes</c> is set to something
        /// unparseable. The real default is AUTO-derived from <c>Lag:PingToSpec</c> (see ReadBotSettings).</summary>
        private const string DefaultRewindLanes = "0,15,30,50,70";

        /// <summary>Default headroom (ms) added to <c>Lag:PingToSpec</c> for the auto rollback horizon. A
        /// player's position-packet staleness can sit this far over PingToSpec without being specced (the spec
        /// metric is a blended EWMA of ping, so it lags and under-weights position staleness); the histogram's
        /// <c>beyond%</c> tail is the signal to raise this if real packets are being clamped.</summary>
        private const int DefaultRewindHorizonMarginMs = 100;

        /// <summary>Default / maximum number of snapshot lanes between the live lane (0) and the horizon when
        /// the lanes are auto-derived. See the <c>Bots:IntermediateLanes</c> help text for what each is for.</summary>
        private const int DefaultIntermediateLanes = 2;
        private const int MaxIntermediateLanes = 3;

        /// <summary>Defaults for the controller's lane auto-tune (<see cref="ReplayController.EnableLaneAutoTune"/>):
        /// how often it reconsiders the intermediate lanes, the headroom it leaves above observed lag, and how
        /// much a lane must be able to tighten before it is worth moving.</summary>
        private const int DefaultLaneRetuneMinutes = 10;
        private const int DefaultLaneRetuneMarginTicks = 3;
        private const int DefaultLaneRetuneFlexTicks = 3;

        /// <summary>Defaults for the rollback's saves mode (<c>Bots:SaveInterval</c> &gt; 0, see
        /// <see cref="SaveSpacing"/>): a save every SaveInterval ticks up to the switch point, every
        /// SaveSparseInterval ticks beyond it; the switch point re-tuned every SaveRetuneInterval minutes to cover
        /// SaveRetuneCoverage % of the rewinds observed; and the SAVESTATS report every SaveStatsInterval minutes.</summary>
        private const int DefaultSaveDenseDepthTicks = 50;
        private const int DefaultSaveSparseIntervalTicks = 25;
        private const int DefaultSaveRetuneMinutes = 10;
        private const int DefaultSaveRetuneCoverage = 95;
        private const int DefaultSaveStatsMinutes = 10;

        /// <summary>Default for <c>Bots:MaxCommandsPerTick</c>: the sim commands per tick the rollback's
        /// command buffer is sized for. A steering bot issues up to 2 a tick (3 when braking), a real player
        /// well under 1, so this covers roughly 60 bots plus players.</summary>
        private const int DefaultMaxCommandsPerTick = 128;

        /// <summary>The sim clock follows the wall clock: each pump runs as many ticks as real time has
        /// moved on since the last one. After a stall it repays the backlog at no more than this many times
        /// the normal pump size per pump, so the catch-up is spread over a few pumps instead of being one
        /// long one that stalls everything queued behind it on the arena thread.</summary>
        private const int MaxCatchUpFactor = 4;

        // DIAG (temporary): the BOTCOMBAT line's window, in sim ticks (one minute).
        private const uint CombatReportTicks = 6000;

        /// <summary>How far (ticks) the sim may fall behind the wall clock before the backlog is written
        /// off instead of repaid. Only reached when the sim cannot run in real time at all; without it the
        /// backlog would grow without bound and every pump would be a maximum-size one forever.</summary>
        private const int MaxTickDebt = 50;

        /// <summary>Ticks between "cannot keep up" warnings.</summary>
        private const uint OverloadWarnIntervalTicks = 1000;

        /// <summary>Speed on each axis (Coordinates1000/tick) below which a bot counts as "nearly stopped" for
        /// the adaptive send back-off (mirrors Continuum sub_43C920's near-stationary check).</summary>
        private const int NearlyStoppedSpeed = 500;

        /// <summary>The most ticks a bot spends turning to line up a ball throw before it throws anyway.</summary>
        private const uint MaxKickAlignTicks = 50;

        /// <summary>How far to inflate walls when building the nav grid. TODO: derive from ship radius.</summary>
        private const int ShipRadiusTiles = 1;


        /// <summary>Most bricks kept waiting for a sim that does not exist yet (no bot has been spawned in the
        /// arena). Comfortably more than a client can show at once; older ones are dropped first.</summary>
        private const int MaxPendingBricks = 512;

        /// <summary>External id for the arena's single simulated ball (ball ID space is separate from ships).</summary>
        private const int SimBallExternalId = 0xBA11;

        public BotsModule(
            IArenaManager arenaManager,
            IMainloop mainloop,
            IFake fake,
            IGame game,
            IArenaTimer arenaTimer,
            IArenaLoop arenaLoop,
            ILogManager logManager,
            ICommandManager commandManager,
            IChat chat,
            IMapData mapData,
            IClientSettings clientSettings,
            IConfigManager configManager,
            IPlayerData playerData)
        {
            _arenaManager = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));
            _mainloop = mainloop ?? throw new ArgumentNullException(nameof(mainloop));
            _fake = fake ?? throw new ArgumentNullException(nameof(fake));
            _game = game ?? throw new ArgumentNullException(nameof(game));
            _arenaTimer = arenaTimer ?? throw new ArgumentNullException(nameof(arenaTimer));
            _arenaLoop = arenaLoop ?? throw new ArgumentNullException(nameof(arenaLoop));
            _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));
            _commandManager = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
            _chat = chat ?? throw new ArgumentNullException(nameof(chat));
            _mapData = mapData ?? throw new ArgumentNullException(nameof(mapData));
            _clientSettings = clientSettings ?? throw new ArgumentNullException(nameof(clientSettings));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
            _models = new LearnedModels(_logManager);
        }

        #region Module life-cycle

        bool IModule.Load(IComponentBroker broker)
        {
            _worldProvider = new PhysicsWorldProvider(_mapData, _clientSettings, _logManager);
            _adKey = _arenaManager.AllocateArenaData<ArenaData>();
            _models.Refresh();

            _seedSync = broker.GetInterface<ISecuritySeedSync>();
            if (_seedSync is not null)
            {
                _seedSync.GetCurrentSeedInfo(out uint greenSeed, out uint doorSeed, out uint timestamp);
                _seeds = new ZoneSeeds(greenSeed, doorSeed, new ServerTick(timestamp));
            }
            SecuritySeedChangedCallback.Register(broker, Callback_SecuritySeedChanged);

            _commandManager.AddCommand("spawnbot", Command_spawnbot);
            _commandManager.AddCommand("spawnturret", Command_spawnturret);
            _commandManager.AddCommand("killbots", Command_killbots);
            _commandManager.AddCommand("botcount", Command_botcount);
            _commandManager.AddCommand("listbots", Command_listbots);
            _commandManager.AddCommand("botkey", Command_botkey);
            _commandManager.AddCommand("loadtest", Command_loadtest);

            _iBotTurretsToken = broker.RegisterInterface<IBotTurrets>(this);
            return true;
        }

        bool IModule.Unload(IComponentBroker broker)
        {
            if (broker.UnregisterInterface(ref _iBotTurretsToken) != 0)
                return false;

            _commandManager.RemoveCommand("spawnbot", Command_spawnbot);
            _commandManager.RemoveCommand("spawnturret", Command_spawnturret);
            _commandManager.RemoveCommand("killbots", Command_killbots);
            _commandManager.RemoveCommand("botcount", Command_botcount);
            _commandManager.RemoveCommand("listbots", Command_listbots);
            _commandManager.RemoveCommand("botkey", Command_botkey);
            _commandManager.RemoveCommand("loadtest", Command_loadtest);

            SecuritySeedChangedCallback.Unregister(broker, Callback_SecuritySeedChanged);
            if (_seedSync is not null)
                broker.ReleaseInterface(ref _seedSync);
            _seeds = null;

            _arenaManager.FreeArenaData(ref _adKey);
            return true;
        }

        bool IArenaAttachableModule.AttachModule(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            // The physics world is created lazily (see EnsureWorld), on the first ?spawnbot — NOT here.
            // At attach time (arena creation) the ClientSettings module may not have loaded the arena's
            // settings yet; configuring the sim then yields all-zero ship settings (no thrust/speed/
            // energy), so the ship spawns frozen. By the time a player spawns a bot, settings are loaded.
            //
            // The heartbeat runs on the ARENA's thread (IArenaTimer), not the mainloop, so it can touch the
            // arena's game state — including IBalls, which asserts it runs on the arena thread.
            ReadBotSettings(arena, ad);
            ad.CatchDelayTicks = ReadCatchDelay(arena);
            _models.Refresh(); // so ?recyclearena is enough to try a new model
            ad.CountConfig = ReadBotCount(arena);
            ad.LastCountCheck = ServerTick.Now;

            ArenaActionCallback.Register(arena, Callback_ArenaAction);
            PlayerPositionPacketCallback.Register(arena, Callback_PlayerPosition);
            WarpToCallback.Register(arena, Callback_WarpTo);
            BricksPlacedCallback.Register(arena, Callback_BricksPlaced);
            GreenCallback.Register(arena, Callback_Green);
            FlagGainCallback.Register(arena, Callback_FlagGain);
            FlagLostCallback.Register(arena, Callback_FlagLost);
            KillCallback.Register(arena, Callback_Kill);
            ShipFreqChangeCallback.Register(arena, Callback_ShipFreqChange);
            PlayerActionCallback.Register(arena, Callback_PlayerAction);
            int pumpMs = (int)ad.PumpTicks * MsPerSimTick;
            _arenaTimer.SetTimer<Arena>(arena, ArenaTimer_Pump, pumpMs, pumpMs, arena, arena);
            ad.Attached = true;
            return true;
        }

        [ConfigHelp<int>("Bots", "SimPumpInterval", ConfigScope.Arena, Default = DefaultSimPumpMs,
            Description = "How often (ms) the bot physics sim advances and real-player packets are applied. " +
                "Smaller = shallower rollback rewinds and more responsive bots, at more per-pump overhead. " +
                "Rounded to a multiple of 10 ms (the sim tick); clamped to [10, 100].")]
        [ConfigHelp<int>("Bots", "ThinkInterval", ConfigScope.Arena, Default = DefaultThinkMs,
            Description = "How often (ms) each bot re-runs its AI decision. Clamped to >= the sim-pump interval.")]
        [ConfigHelp<int>("Bots", "SendInterval", ConfigScope.Arena, Default = DefaultSendMs,
            Description = "How often (ms) a bot's position is broadcast to clients. A human client sends " +
                "~10-20 ms while active; weapon fires are sent immediately regardless. Clamped to >= the sim-pump interval.")]
        [ConfigHelp("Bots", "RewindLanes", ConfigScope.Arena,
            Description = "Comma-separated snapshot lane delays (ticks) for the real-player rollback: the rewind " +
                "checkpoints and horizon (0 is implied). LEAVE UNSET to let the server manage them — the deepest " +
                "lane becomes Lag:PingToSpec + Bots:RewindHorizonMargin, with Bots:IntermediateLanes lanes under " +
                "it that the server re-seats to fit the lag it observes (Bots:LaneRetuneInterval). Setting this " +
                "is a full manual override: the lanes stay exactly as listed and are never re-seated.")]
        [ConfigHelp<int>("Bots", "IntermediateLanes", ConfigScope.Arena, Default = DefaultIntermediateLanes, Min = 0, Max = MaxIntermediateLanes,
            Description = "How many rollback snapshot lanes sit between the live lane (0) and the rewind horizon. " +
                "Ignored when Bots:RewindLanes is set. A real player's packet always arrives a little late; the " +
                "sim rewinds to the nearest lane older than the packet and re-simulates forward from there, so " +
                "each lane is a checkpoint that caps how far that re-simulation has to run. Each lane is also a " +
                "full extra copy of the sim that is advanced every tick, so more is not free. The server places " +
                "these lanes itself from the lag it observes (see Bots:LaneRetuneInterval). " +
                "2 is what a zone normally needs: a 'crowd' lane just above the lag of most players, and a 'laggy' " +
                "lane just above the players who lag noticeably more, leaving the horizon for rare spikes. " +
                "3 can help a zone that has players from two distinct regions online together (say US and EU) " +
                "and ALSO gets occasional really laggy players: each region gets a lane and the worst laggers " +
                "get their own, instead of every one of their packets rewinding to the horizon. Two regions " +
                "without such laggers, or one region with them, are already covered by 2. " +
                "1 saves CPU on a small or single-region zone. 0 leaves only the horizon.")]
        [ConfigHelp<int>("Bots", "LaneRetuneInterval", ConfigScope.Arena, Default = DefaultLaneRetuneMinutes,
            Description = "Minutes between re-seats of the intermediate rollback lanes. Each interval the server " +
                "looks at how late real-player packets actually were and moves the lanes to sit just above each " +
                "group of lag it saw. Lanes only move for a reason: one found too shallow for the lag observed is " +
                "always deepened, one that could be shallower is moved only if it would tighten by more than " +
                "Bots:LaneRetuneFlex. With too little traffic to judge by (an empty or near-empty arena) the " +
                "lanes stay exactly where they are. Never changes the horizon or the number of lanes, needs no " +
                "restart, and does not affect what the simulation computes. 0 = off (lanes stay at their " +
                "starting spread). Ignored when Bots:RewindLanes is set.")]
        [ConfigHelp<int>("Bots", "LaneRetuneFlex", ConfigScope.Arena, Default = DefaultLaneRetuneFlexTicks,
            Description = "Ticks (10 ms each) a rollback lane must be able to tighten by before a re-seat moves " +
                "it. Keeps the lanes from being shuffled every interval over a tick or two of noise. A lane that " +
                "is too shallow is always deepened regardless.")]
        [ConfigHelp<int>("Bots", "LaneRetuneMargin", ConfigScope.Arena, Default = DefaultLaneRetuneMarginTicks,
            Description = "Ticks (10 ms each) of headroom a re-seated rollback lane keeps above the lag it is " +
                "placed for, so ordinary jitter does not push packets past it to the next, deeper lane.")]
        [ConfigHelp<int>("Bots", "SaveInterval", ConfigScope.Arena, Default = 0, Min = 0, Max = 50,
            Description = "Ticks (10 ms each) between saves of the sim, for the real-player rollback in SAVES mode; " +
                "0 = lanes (the Bots:IntermediateLanes / Bots:LaneRetune* settings). In saves mode only the live " +
                "sim is advanced each tick, and a late packet rewinds to the newest save before it, instead of to " +
                "a lane — every lane being a full copy of the sim advanced every tick. Measured: 2-4x less CPU " +
                "than lanes, the same results. Memory: lanes cost a fixed amount; saves cost what is in play (each " +
                "live weapon is 128 bytes in every save) times the saves held (see Bots:SaveDenseDepth), so a busy " +
                "arena with a deep horizon can hold more with saves. The horizon is the deepest of " +
                "Bots:RewindLanes, or Lag:PingToSpec + Bots:RewindHorizonMargin. 5 is a good value.")]
        [ConfigHelp<int>("Bots", "SaveDenseDepth", ConfigScope.Arena, Default = DefaultSaveDenseDepthTicks, Min = 0, Max = 1000,
            Description = "Saves mode: the switch point (ticks) — saves are every Bots:SaveInterval ticks for the " +
                "latest SaveDenseDepth ticks and every Bots:SaveSparseInterval ticks beyond, to the horizon. Most " +
                "late packets are a ping or two late; a rewind later than the switch point replays up to " +
                "SaveSparseInterval ticks more than it must, and in exchange far fewer saves are held. Only where it " +
                "starts when Bots:SaveRetuneInterval is on. 0 = one save every Bots:SaveInterval ticks throughout.")]
        [ConfigHelp<int>("Bots", "SaveSparseInterval", ConfigScope.Arena, Default = DefaultSaveSparseIntervalTicks, Min = 0, Max = 1000,
            Description = "Saves mode: ticks between the saves beyond the switch point (Bots:SaveDenseDepth); rounded " +
                "up to a multiple of Bots:SaveInterval. 0 (or no more than SaveInterval) = one save every " +
                "SaveInterval ticks throughout.")]
        [ConfigHelp<int>("Bots", "SaveRetuneInterval", ConfigScope.Arena, Default = DefaultSaveRetuneMinutes, Min = 0, Max = 1440,
            Description = "Saves mode: minutes between re-tunes of the switch point (Bots:SaveDenseDepth). Each " +
                "interval the server moves it to just above the lateness Bots:SaveRetuneCoverage % of the rewinds " +
                "were within: deeper whenever that is deeper, shallower only when it is clearly so; an empty or " +
                "near-empty arena leaves it. Changes what rewinds cost and the memory held, never what the sim " +
                "computes. 0 = off: the switch point stays at Bots:SaveDenseDepth (the SAVESTATS report then says " +
                "when it should be moved).")]
        [ConfigHelp<int>("Bots", "SaveRetuneCoverage", ConfigScope.Arena, Default = DefaultSaveRetuneCoverage, Min = 50, Max = 100,
            Description = "Saves mode: the share (%) of rewinds the switch point is placed to cover — for the re-tune " +
                "and for the SAVESTATS report's suggestion and warning. The rest, the laggiest, rewind to a sparse save.")]
        [ConfigHelp<int>("Bots", "SaveStatsInterval", ConfigScope.Arena, Default = DefaultSaveStatsMinutes, Min = 0, Max = 1440,
            Description = "Saves mode: minutes between SAVESTATS reports — how many rewinds there were, how late " +
                "(percentiles), how many were later than the switch point, what the save spacing cost, and the " +
                "switch point that would have covered Bots:SaveRetuneCoverage % of them; with the re-tune off, a " +
                "warning when the switch point should move. 0 = off.")]
        [ConfigHelp<int>("Bots", "MaxCommandsPerTick", ConfigScope.Arena, Default = DefaultMaxCommandsPerTick, Min = 16, Max = 4096,
            Description = "The most sim commands per 10 ms tick the rollback's command buffer is sized for. " +
                "Every command is kept until the deepest rollback lane has replayed it, so the buffer holds " +
                "this many times the rewind horizon (in saves mode, the horizon plus the sparse save interval). A bot issues up to 2 a tick while steering (3 when " +
                "braking), a real player well under 1, so the default suits about 60 bots plus players. If " +
                "more arrive than fit, the sim refuses the excess — bots stop responding and player input is " +
                "lost — and the server logs a warning that says so. Raising it costs memory, and a little CPU " +
                "on every rewind.")]
        [ConfigHelp<int>("Bots", "NavSearchLimit", ConfigScope.Arena, Default = GridNavigation.DefaultMaxSearchExpansions, Min = 1024, Max = 1048576,
            Description = "The most map tiles one bot path search may examine before giving up. Without a limit, a " +
                "search for a target that cannot be reached (walled off by bricks, say) examines the whole map " +
                "before it can tell, which stalls the arena for hundreds of milliseconds. A search that hits the " +
                "limit is treated as 'no path' and the bot steers locally instead. It has to be higher than the " +
                "longest real route on the map needs: raise it for large maze-like maps if bots stop finding " +
                "routes they should; lower it if path searches are costing too much.")]
        [ConfigHelp<int>("Bots", "RewindHorizonMargin", ConfigScope.Arena, Default = DefaultRewindHorizonMarginMs,
            Description = "Headroom (ms) added to Lag:PingToSpec for the auto rollback horizon (when " +
                "Bots:RewindLanes is unset). Covers the staleness a player can carry over PingToSpec before the " +
                "spec metric's EWMA catches up. Raise it if the histogram shows a non-trivial 'beyond' tail.")]
        [ConfigHelp<int>("Bots", "LaneStatsInterval", ConfigScope.Arena, Default = 0,
            Description = "Minutes between staleness-histogram reports — the cumulative distribution of how late " +
                "real-player packets arrived, to help tune Bots:RewindLanes. 0 = off.")]
        [ConfigHelp<int>("Bots", "LaneStatsBucket", ConfigScope.Arena, Default = 5,
            Description = "Staleness-histogram slice width in ticks (10 ms each). Smaller = finer distribution " +
                "at the cost of a wider log line. Only used when Bots:LaneStatsInterval > 0.")]
        private void ReadBotSettings(Arena arena, ArenaData ad)
        {
            ConfigHandle ch = arena.Cfg!;

            ad.Diagnostics = ReadDiagnostics(arena);

            int pumpMs = _configManager.GetInt(ch, "Bots", "SimPumpInterval", DefaultSimPumpMs);
            pumpMs = Math.Clamp((pumpMs / MsPerSimTick) * MsPerSimTick, MsPerSimTick, 100); // multiple of a tick, [10,100]
            if (pumpMs < MsPerSimTick) pumpMs = MsPerSimTick;
            ad.PumpTicks = (uint)(pumpMs / MsPerSimTick);

            int thinkMs = _configManager.GetInt(ch, "Bots", "ThinkInterval", DefaultThinkMs);
            ad.ThinkTicks = (uint)Math.Max(ad.PumpTicks, (uint)(Math.Max(MsPerSimTick, thinkMs) / MsPerSimTick));

            int sendMs = _configManager.GetInt(ch, "Bots", "SendInterval", DefaultSendMs);
            ad.SendTicks = (uint)Math.Max(ad.PumpTicks, (uint)(Math.Max(MsPerSimTick, sendMs) / MsPerSimTick));

            // Lanes: an explicit Bots:RewindLanes wins (full manual control); otherwise AUTO-derive — the
            // deepest lane (horizon) = Lag:PingToSpec + Bots:RewindHorizonMargin, because a player whose packet
            // staleness exceeds that is being specced anyway (LagAction specs on a blended EWMA of ping, so
            // staleness can run a bit over PingToSpec before the average crosses — hence the margin, not a pin).
            //
            // Under the horizon go Bots:IntermediateLanes lanes. Where they start is only a first guess: the
            // controller re-seats them itself from the lag it observes (Bots:LaneRetuneInterval).
            string? lanesCfg = _configManager.GetStr(ch, "Bots", "RewindLanes");
            ad.AutoTuneLanes = false;
            ad.LaneRetuneMinutes = 0;
            if (string.IsNullOrWhiteSpace(lanesCfg))
            {
                int pingToSpecMs = _configManager.GetInt(ch, "Lag", "PingToSpec", 600);
                int marginMs = _configManager.GetInt(ch, "Bots", "RewindHorizonMargin", DefaultRewindHorizonMarginMs);
                int horizonTicks = Math.Clamp((pingToSpecMs + marginMs) / MsPerSimTick, 20, 200);
                int intermediates = Math.Clamp(
                    _configManager.GetInt(ch, "Bots", "IntermediateLanes", DefaultIntermediateLanes), 0, MaxIntermediateLanes);
                ad.Lanes = BuildAutoLanes(horizonTicks, intermediates);

                int retuneMin = Math.Clamp(_configManager.GetInt(ch, "Bots", "LaneRetuneInterval", DefaultLaneRetuneMinutes), 0, 24 * 60);
                if (retuneMin > 0 && ad.Lanes.Length > 2)
                {
                    int tuneMargin = Math.Clamp(_configManager.GetInt(ch, "Bots", "LaneRetuneMargin", DefaultLaneRetuneMarginTicks), 0, 20);
                    int tuneFlex = Math.Clamp(_configManager.GetInt(ch, "Bots", "LaneRetuneFlex", DefaultLaneRetuneFlexTicks), 0, 20);
                    ad.LaneTune = new LaneAutoTuneOptions(
                        (uint)retuneMin * 60u * 100u, tuneMargin, tuneFlex, LaneAutoTuneOptions.Default.MinSamples); // minutes → ticks (100/s)
                    ad.LaneRetuneMinutes = retuneMin;
                    ad.AutoTuneLanes = true;
                }
            }
            else
            {
                ad.Lanes = ParseLanes(lanesCfg);
            }

            // Saves mode (Bots:SaveInterval > 0): the same horizon, rewound to from saves of the live sim instead of
            // lanes — the lane count and lane re-seating do not apply; the switch point between dense and sparse
            // saves has a re-tune of its own.
            ad.Saves = default;
            ad.AutoTuneSaves = false;
            ad.SaveRetuneMinutes = 0;
            ad.SaveStatsIntervalTicks = 0;
            int saveInterval = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveInterval", 0), 0, 50);
            if (saveInterval > 0)
            {
                int denseDepth = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveDenseDepth", DefaultSaveDenseDepthTicks), 0, 1000);
                int sparse = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveSparseInterval", DefaultSaveSparseIntervalTicks), 0, 1000);
                ad.Saves = new SaveSpacing((uint)saveInterval, (uint)denseDepth, (uint)sparse);
                ad.Lanes = [0, ad.Lanes[^1]];
                ad.AutoTuneLanes = false;
                ad.LaneRetuneMinutes = 0;

                ad.SaveCoverage = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveRetuneCoverage", DefaultSaveRetuneCoverage), 50, 100);
                int retuneMin = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveRetuneInterval", DefaultSaveRetuneMinutes), 0, 24 * 60);
                if (retuneMin > 0 && ad.Saves.IsMixed)
                {
                    SaveSpacingAutoTuneOptions d = SaveSpacingAutoTuneOptions.Default;
                    ad.SaveTune = new SaveSpacingAutoTuneOptions(
                        (uint)retuneMin * 60u * 100u, ad.SaveCoverage, d.MarginTicks, d.FlexTicks, d.MinSamples); // minutes → ticks (100/s)
                    ad.SaveRetuneMinutes = retuneMin;
                    ad.AutoTuneSaves = true;
                }

                int saveStatsMin = Math.Clamp(_configManager.GetInt(ch, "Bots", "SaveStatsInterval", DefaultSaveStatsMinutes), 0, 24 * 60);
                ad.SaveStatsIntervalTicks = (uint)saveStatsMin * 60u * 100u; // minutes → ticks (100/s)
            }

            ad.MaxCommandsPerTick = Math.Clamp(
                _configManager.GetInt(ch, "Bots", "MaxCommandsPerTick", DefaultMaxCommandsPerTick), 16, 4096);

            ad.NavSearchLimit = Math.Clamp(
                _configManager.GetInt(ch, "Bots", "NavSearchLimit", GridNavigation.DefaultMaxSearchExpansions), 1024, 1 << 20);

            int statsMin = _configManager.GetInt(ch, "Bots", "LaneStatsInterval", 0);
            ad.StatsIntervalTicks = statsMin > 0 ? (uint)statsMin * 60u * 100u : 0u; // minutes → ticks (100/s)

            // Fixed-width staleness slices from 0 to the horizon (+ 1 overflow bucket). Width is configurable so
            // an op can trade resolution against log width; the count follows from the deepest lane (horizon).
            ad.StatsBucketTicks = (uint)Math.Max(1, _configManager.GetInt(ch, "Bots", "LaneStatsBucket", 5));
            uint horizon = ad.Lanes[^1];
            int slices = (int)((horizon + ad.StatsBucketTicks - 1) / ad.StatsBucketTicks); // ceil(horizon / width)
            ad.StaleBuckets = new long[slices + 1]; // + overflow (staler than the horizon)
        }

        [ConfigHelp<bool>("Bots", "Diagnostics", ConfigScope.Arena, Default = false,
            Description = "Whether to log what the bots and their sim are doing, for debugging and load tests: each second " +
                "a REWIND line (rollbacks and what the sim costs), the ball, and, with 8 bots or fewer, each bot's state " +
                "and surroundings; and every hit, bomb and bot death. That is hundreds of MB a day for each arena with " +
                "bots. Changes apply at once.")]
        private bool ReadDiagnostics(Arena arena) => _configManager.GetBool(arena.Cfg!, "Bots", "Diagnostics", false);

        // Parses a "0,15,30,50,70" lane list into sorted, deduped, ascending tick delays with 0 guaranteed
        // present (the canonical lane). Falls back to the default on empty/garbage so a typo can't disable bots.
        private uint[] ParseLanes(string? text)
        {
            SortedSet<uint> set = [0];
            if (!string.IsNullOrWhiteSpace(text))
            {
                foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (uint.TryParse(part, out uint v))
                        set.Add(v);
            }
            if (set.Count <= 1)
                return [0, 15, 30, 50, 70];
            uint[] lanes = new uint[set.Count];
            set.CopyTo(lanes);
            return lanes;
        }

        // Builds the STARTING lane set for a derived horizon: 0 (canonical), the horizon, and `intermediates`
        // lanes between them. These are only where the lanes sit until the controller's auto-tune has seen
        // enough real traffic to place them properly, so they are the proportions that held up best in the
        // LoadClient runs at a 70-tick horizon ({0,25,50,70}; and the historical {0,15,30,50,70} for three).
        // Deduped (a small horizon can round two fractions together).
        private static uint[] BuildAutoLanes(int horizonTicks, int intermediates)
        {
            double[] frac = intermediates switch
            {
                <= 0 => [],
                1 => [0.36],
                2 => [0.36, 0.71],
                _ => [0.214, 0.429, 0.714],
            };
            SortedSet<uint> set = [0, (uint)horizonTicks];
            foreach (double f in frac)
                set.Add((uint)Math.Round(f * horizonTicks));
            uint[] lanes = new uint[set.Count];
            set.CopyTo(lanes);
            return lanes;
        }

        bool IArenaAttachableModule.DetachModule(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            // Stop the heartbeat, then wait until the arena's thread has drained everything queued for it
            // (a running tick, plus any spawn/kill work items) before touching the bot state here on the
            // mainloop. After the drain the arena's thread is no longer a writer, so this teardown is safe.
            _arenaTimer.ClearTimer<Arena>(arena, ArenaTimer_Pump, arena);
            ArenaActionCallback.Unregister(arena, Callback_ArenaAction);
            PlayerPositionPacketCallback.Unregister(arena, Callback_PlayerPosition);
            WarpToCallback.Unregister(arena, Callback_WarpTo);
            BricksPlacedCallback.Unregister(arena, Callback_BricksPlaced);
            GreenCallback.Unregister(arena, Callback_Green);
            FlagGainCallback.Unregister(arena, Callback_FlagGain);
            FlagLostCallback.Unregister(arena, Callback_FlagLost);
            KillCallback.Unregister(arena, Callback_Kill);
            ShipFreqChangeCallback.Unregister(arena, Callback_ShipFreqChange);
            PlayerActionCallback.Unregister(arena, Callback_PlayerAction);
            _arenaLoop.WaitForArenaWorkItemDrain(arena);

            foreach (Bot bot in ad.Bots)
            {
                if (bot.Turret is not null)
                    _turrets.TryRemove(bot.Player, out _);
                LetGo(ad, bot.Player);
                _fake.EndFaked(bot.Player);
            }

            StopBallGame(ad, arena);
            if (ad.CarryFlags is not null)
                arena.ReleaseInterface(ref ad.CarryFlags);
            if (ad.Balls is not null)
                arena.ReleaseInterface(ref ad.Balls);
            if (ad.WatchDamage is not null)
                arena.ReleaseInterface(ref ad.WatchDamage);

            ad.World?.SetEventListener(null);
            ((IResettable)ad).TryReset();
            return true;
        }

        #endregion

        #region Real-player feed

        // Mirror every real player's motion into the arena's simulation so the world model — and therefore
        // every bot — reflects reality. Bots are excluded (they are driven by the sim, not fed back into it).
        //
        // This fires on the mainloop (or the arena thread when Net:HandlePacketsOnArenaThread is on), which
        // is NOT necessarily the arena thread that owns the sim. So it must not touch the sim directly: it
        // only copies the packet into a lock-free queue that the heartbeat drains on the arena thread. This
        // is the hot path (every real player, ~10 Hz), so it takes no lock.
        private void Callback_PlayerPosition(Player player, ref readonly C2S_PositionPacket positionPacket, ref readonly ExtraPositionData extra, bool hasExtraPositionData)
        {
            if (player.Type == ClientType.Fake)
                return;

            // Spectators don't collide or fire, so feeding their motion into the sim does nothing useful — and
            // once commands are stamped at the packet's (past) tick, every spectator packet would spuriously
            // trigger a rollback rebuild. Skip them; they're fed again the moment they enter a ship.
            if (player.Ship == ShipType.Spec)
                return;

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad) || ad.World is null)
                return;

            ad.PositionInputs.Enqueue(new PositionInput(player, player.Ship, player.Freq, in positionPacket));
        }

        // A server op issued ?warpto (any IGame.WarpTo) on a player. If it's one of our bots, hand the warp to
        // its SIMULATED ship — the bot has no real client, so the 0x32 warp packet goes nowhere, and the sim is
        // its client. The sim warps it as Continuum's client would (a blocked tile falls back to a random spot)
        // and flashes it (WarpFlash). Lets ops reposition / unstick a single bot with the standard command.
        // Fires on the caller's (command/mainloop) thread, so the sim mutation is routed onto the arena's thread
        // like ?spawnbot. Coordinates are TILE coords (matching the warp packet).
        private void Callback_WarpTo(Player player, short tileX, short tileY)
        {
            if (player.Type != ClientType.Fake)
                return;

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad) || ad.World is null)
                return;

            int playerId = player.Id;
            _arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                ReplayController? world = ad.World;
                if (world is null)
                    return;

                Bot? bot = FindBot(ad, playerId);
                if (bot is null)
                    return;

                world.EnqueueCommand(PhysicsAdapter.ShipWarpCommand(bot.ShipSlot, world.CurrentTick + 1, tileX, tileY));
            }, arena);
        }

        // The server has ruled on a death — one a real player's client reported (its death packet), or a bot's, which
        // HandleDeath reported for it (IGame.FakeDeath): the kill packet has gone to every client. The sim gets the same
        // ruling (PlayerDeath) — the killer's reward and flags, the death green, and the explosion if the sim had not
        // seen that death itself. Fires wherever the server handles deaths, so it only queues the ruling for the pump.
        private void Callback_Kill(Arena arena, Player killer, Player killed, short bounty, short flagCount, short points, Prize green)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad) || ad.World is null)
                return;

            // The kill packet carries the points before the flagger bonus, which the Game module adds after sending it
            // (clients apply the bonus themselves, as does the sim). Undo it to get what the packet said.
            short packetPoints = points;
            if (points > 0 && killer.Packet.FlagsCarried > 0)
            {
                int multiplier = _configManager.GetInt(arena.Cfg!, "Flag", "FlaggerKillMultiplier", 0);
                if (multiplier > 0)
                    packetPoints = (short)(points / (1 + multiplier));
            }

            ad.KillVerdicts.Enqueue(new KillVerdict(killed.Id, killer.Id, packetPoints, flagCount, (sbyte)green, ServerTick.Now));
        }

        // The server changed a player's ship and/or freq (a request granted, a staff command, a balancer). The sim
        // applies it as Continuum's clients do on the server's 0x0D / 0x1D packet. Only noted here (any thread);
        // the pump works out what changed against what the sim has (DrainShipChanges).
        private void Callback_ShipFreqChange(Player player, ShipType newShip, ShipType oldShip, short newFreq, short oldFreq)
        {
            Arena? arena = player.Arena;
            if (arena is not null && arena.TryGetExtraData(_adKey, out ArenaData? ad) && ad.World is not null)
                ad.ShipChanges.Enqueue(new ShipChange(player, newShip, newFreq, ServerTick.Now));
        }

        // A player entered or left the arena. The sim needs the arena's head count (SetArenaPlayerCount), and a
        // leaving player's ship has to go. Only noted here (any thread); the pump does the rest.
        private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
        {
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (action == PlayerAction.EnterArena || action == PlayerAction.LeaveArena)
                Volatile.Write(ref ad.RosterChanged, 1);

            if (action == PlayerAction.LeaveArena && ad.World is not null)
                ad.Departures.Enqueue(new Departure(player, ServerTick.Now));
        }

        // The server's brick module has placed brick(s) — a real player's, or a staff command's. The sim has
        // to have them too, or bots fly straight through walls every client can see. This can fire on any
        // thread, and `bricks` is a pooled list the brick module takes back as soon as we return, so only
        // copy the (value-type) entries into a lock-free queue; the pump hands them to the sim.
        private void Callback_BricksPlaced(Arena arena, Player? player, IReadOnlyList<BrickData> bricks)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            for (int i = 0; i < bricks.Count; i++)
                ad.BrickInputs.Enqueue(bricks[i]);

            // Nothing drains the queue until the arena has a sim (the first bot spawned). Until then keep
            // only the most recent bricks, so an arena that never gets a bot cannot grow it forever.
            while (ad.BrickInputs.Count > MaxPendingBricks && ad.BrickInputs.TryDequeue(out _)) { }
        }

        // The server's flag game changed how many flags a player carries. For a bot, the sim needs the new
        // count (it applies the flag-carrier rules to the bot's ship). Like the brick callback this can fire
        // on any thread, so it only notes WHO changed; the pump reads the count and tells the sim.
        private void Callback_FlagGain(Arena arena, Player player, short flagId, FlagPickupReason reason)
            => NoteFlagCountChanged(arena, player);

        private void Callback_FlagLost(Arena arena, Player player, short flagId, FlagLostReason reason)
            => NoteFlagCountChanged(arena, player);

        private void NoteFlagCountChanged(Arena arena, Player player)
        {
            if (player.Type == ClientType.Fake && arena.TryGetExtraData(_adKey, out ArenaData? ad))
                ad.FlagChanges.Enqueue(player);
        }

        // The Security module has picked new door and green seeds (it does once a minute) and is sending them
        // to every client. Fires on the mainloop thread, so only note them; each arena's pump hands them to
        // its sim on its own thread (SyncSeeds).
        private void Callback_SecuritySeedChanged(uint greenSeed, uint doorSeed, ServerTick timestamp)
            => _seeds = new ZoneSeeds(greenSeed, doorSeed, timestamp);

        #endregion

        #region Bot heartbeat

        // The bot SIM-PUMP. Runs on the ARENA's thread (via IArenaTimer) — the single writer of all bot state,
        // so every call below (IBalls, FakePosition, FakeDeath, the sim) is made directly. This is ONE of the
        // three decoupled cadences (see AttachModule): it advances physics and drains real-player packets every
        // pump (small, so rewind staleness stays low); AI Think() runs every ThinkTicks; position SEND
        // runs every SendTicks (and immediately on a fire). All three are gated off world.CurrentTick below.
        private bool ArenaTimer_Pump(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return true;

            // The turrets the arena's config places ([Turrets] Placements), once the arena is up: its settings are
            // loaded by then (the sim is built from them). Made on the mainloop, where players are made.
            if (!ad.ConfigTurretsQueued && arena.Status == ArenaState.Running)
            {
                ad.ConfigTurretsQueued = true;
                _mainloop.QueueMainWorkItem(SpawnConfigTurrets, arena);
            }

            // The bots the arena keeps by itself ([Bots] Count), once a second.
            MaintainBotCount(ad, arena);

            if (ad.World is null)
                return true; // keep the timer alive; nothing to simulate yet

            ReplayController world = ad.World;

            // ---- SIM CLOCK: run as many ticks as real time has moved on, not a fixed number per pump. ----
            // The arena timer re-arms only after this method returns, so pumps arrive every
            // (SimPumpInterval + however long the pump took), not every SimPumpInterval. Advancing a fixed
            // number of ticks each time therefore ran the sim slow — a 12 ms pump on a 20 ms interval gave
            // 0.6x real time, and it got worse the busier the arena was. TickDebt is how many ticks the sim
            // owes the wall clock; each pump adds what has elapsed and repays what it can.
            ServerTick now = ServerTick.Now;
            int elapsed = now - ad.LastPumpTime;
            ad.LastPumpTime = now;
            if (elapsed > 0)
                ad.TickDebt += elapsed;

            int maxSteps = (int)ad.PumpTicks * MaxCatchUpFactor;
            if (ad.TickDebt > MaxTickDebt)
            {
                // More than half a second behind: the sim cannot run in real time at this load (or the process
                // was frozen). Write the backlog off rather than repay it — repaying would only make every
                // pump longer and put the sim further behind. Sim time slips against the wall clock by the
                // amount written off; the warning below says so.
                int writtenOff = ad.TickDebt - maxSteps;
                ad.SkippedTicks += writtenOff;
                ad.SkippedTotal += writtenOff;
                ad.TickDebt = maxSteps;
            }

            int steps = Math.Min(ad.TickDebt, maxSteps);
            if (steps <= 0)
                return true; // fired again inside the same 10 ms tick: nothing to simulate yet

            // PERF (temporary): time the pump BODY (drain + think + sim + events + send) — the number the
            // LoadClient test reads. Excludes the periodic diag/histogram logging below (that is scaffolding).
            long pumpStart = Stopwatch.GetTimestamp();

            // Pull real players' latest positions/fire out of the lock-free queue and into the sim before
            // anything reads the world this pump. Doing this EVERY pump (not every 100 ms) is what keeps the
            // rollback staleness ≈ the pump interval.
            SyncSeeds(ad, arena, world, now);
            DrainPositionInputs(ad, arena, world, now);
            DrainShipChanges(ad, arena, world, now);
            DrainDepartures(ad, world, now);
            DrainKillVerdicts(ad, world, now);
            DrainBrickInputs(ad, arena, world, now);
            DrainGreenInputs(ad, world, now);
            DrainFlagChanges(ad, world);
            SyncArenaPlayerCount(ad, arena, world);

            // Ball (Mode 3): the SERVER owns ownership; the sim only PREDICTS. Reconcile the sim to the
            // server's authoritative ball each pump (seeds it, and corrects last pump's misprediction).
            ReconcileBallToSim(ad, arena, world);
            SyncBallGame(ad, arena, world);
            KeepCarryTimes(ad, world);

            // PERF (temporary): where the pump's time goes — drain / think / sim ticks / everything else.
            long splitMark = Stopwatch.GetTimestamp();
            ad.SplitDrain += splitMark - pumpStart;

            // ---- THINK cadence: re-decide each bot + refresh the nav overlay. The decision is HELD between
            //      updates and executed by every pump below, so a slower Think still yields smooth motion. ----
            if (world.CurrentTick - ad.LastThinkTick >= ad.ThinkTicks)
            {
                ad.LastThinkTick = world.CurrentTick;
                ThinkAllBots(ad, arena, world);
            }
            {
                long afterThink = Stopwatch.GetTimestamp();
                ad.SplitThink += afterThink - splitMark;
                splitMark = afterThink;
            }

            // ---- SIM pump: steer each bot every tick (rate-limited turn + thrust → real ship motion) — from a
            //      per-tick brain's Control, else from the decision held since Think — fire guns and bombs on any
            //      tick a per-tick brain asks, apply the other one-shot actions (items, kick) ONCE per decision, and
            //      advance the sim a tick at a time (so the event collector sees every tick's combat events). ----
            for (int sub = 0; sub < steps; sub++)
            {
                uint cmdTick = world.CurrentTick + 1;
                BallWatch? ballGame = SeeBallGame(ad, world);
                foreach (Bot bot in ad.Bots)
                {
                    // Dead or entering, read every tick rather than at the last Think, so a bot killed part way
                    // through a decision stops at once: don't steer or fire a corpse (fixes phantom rapid-fire
                    // after death).
                    ref readonly ShipState simShip = ref world.Canonical.Ships[bot.ShipSlot];
                    bool dead = simShip.DeathRemainingTimer > 0 || simShip.EnterDelayRemaining > 0
                        || bot.Turret is { Destroyed: true }; // a destroyed turret never comes back (removed by RemoveDestroyedTurrets)
                    ITickControlledBrain? controlled = bot.Brain as ITickControlledBrain;
                    if (dead)
                    {
                        bot.IsDead = true;
                        continue;
                    }
                    if (bot.IsDead && controlled is null)
                        continue; // back in play, but a Think-only brain has no decision until its next Think
                    bot.IsDead = false;

                    // A per-tick brain works out this tick's input from fresh state (target, facing) — Think chose
                    // the action, Control runs it. Any other brain's decision is held from its last Think.
                    BotDecision d = bot.Decision;
                    if (controlled is not null)
                    {
                        BotContext context = new()
                        {
                            World = world,
                            Navigation = ad.Nav!, // non-null whenever World is (both built in EnsureWorld)
                            ShipSlot = bot.ShipSlot,
                            SelfId = new ID(bot.Player.Id),
                            CurrentTick = world.CurrentTick,
                            Agent = bot.Nav,
                            Ball = bot.Ball, // as built at the last Think
                            Watch = ad.Watch,
                            Game = ballGame,
                        };
                        long controlStart = Stopwatch.GetTimestamp();
                        d = controlled.Control(in context);
                        ad.SplitControl += Stopwatch.GetTimestamp() - controlStart;
                    }

                    // Multifire as the brain asks, before this tick's shot. A learned bot that does not say has it off, as in
                    // training: the sim switches it on with the green, at every spawn. A scripted bot says while it fights
                    // (EngageEnemy); anything else leaves it as it is.
                    if ((d.MultiFire ?? (bot.Brain is LearnedBrain ? false : null)) is bool spread && spread != simShip.MultiFireEnabled)
                        world.EnqueueCommand(PhysicsAdapter.MultiFireCommand(bot.ShipSlot, cmdTick, spread));

                    // Antiwarp as the brain asks (BotProfile.UseAntiWarp); a brain that does not say leaves it as it is.
                    if (d.AntiWarp is bool antiWarp && antiWarp != simShip.AntiWarpEnabled)
                        world.EnqueueCommand(PhysicsAdapter.AntiWarpCommand(bot.ShipSlot, cmdTick, antiWarp));

                    // A fresh decision to kick replaces (or cancels) the one being lined up. Latched from the
                    // decision Think made, once, whatever the per-tick input says.
                    if (bot.NewDecisionPending && sub == 0)
                    {
                        bot.KickPending = bot.Decision.BallAction == BallIntent.Fire;
                        bot.KickTarget = bot.Decision.BallTarget;
                        bot.KickDeadline = cmdTick + MaxKickAlignTicks;
                    }

                    // A throw leaves along the ship's facing, so a bot lining up a kick turns to the facing that sends
                    // the ball at its target, and throws once it is there (TryBotKick). Until then that facing
                    // overrides the decision's.
                    byte steerRotation = d.Rotation;
                    if (bot.KickPending)
                        steerRotation = TryBotKick(ad, world, bot, cmdTick, steerRotation);

                    world.SteerShip(new ID(bot.Player.Id), cmdTick, steerRotation, d.ThrustOn, d.AfterburnerOn);

                    // Reverse thrust (brake): SteerShip only does forward thrust, so issue a ThrustOnly with
                    // ThrustReverse ourselves. It turns toward d.Rotation (via SteerShip) while decelerating.
                    if (d.ThrustReverse)
                        world.EnqueueCommand(new PhysicsCommand
                        {
                            Tick = cmdTick,
                            Kind = CommandKind.ThrustOnly,
                            ShipSlot = bot.ShipSlot,
                            ThrustReverse = true,
                            AfterburnerOn = d.AfterburnerOn,
                        });

                    // The fire key. The sim runs it as the bot's client would (fire delay, energy, safe zone); if
                    // the shot goes out it says so (FireCommitted), and CaptureBotFires records what the weapon
                    // packet has to carry.
                    //  - A per-tick brain's guns and bombs: on every tick its input asks. It asks only when the
                    //    shot would hit (EngageEnemy), so this is the whole point of controlling per tick.
                    //  - A per-tick brain's items (repel, burst, thor, decoy, …): the first tick its input asks within
                    //    each of its decisions (ITickControlledBrain.Decisions), so one that decides part way through
                    //    a Think window (danger arriving) can still repel. An item pressed every tick would empty the
                    //    inventory in a second (a repel's reason to fire stays true until the fire has moved off).
                    //  - Every key of a Think-only brain: ONCE per decision, on the first pump tick after a new Think.
                    //  - A mine counts as an item: a decision held for several ticks lays one.
                    if (controlled is not null && d.Fire != WeaponTypes.None)
                    {
                        if (IsGunOrBomb(d.Fire) && !d.LayMine)
                            world.EnqueueCommand(PhysicsAdapter.WeaponFireCommand(bot.ShipSlot, cmdTick, d.Fire));
                        else if (bot.ItemDecision != controlled.Decisions)
                        {
                            world.EnqueueCommand(PhysicsAdapter.WeaponFireCommand(bot.ShipSlot, cmdTick, d.Fire, d.LayMine));
                            bot.ItemDecision = controlled.Decisions;
                        }
                    }
                    // The keys that are no weapon's (throw, portal, warp, rocket): once for each decision, like items.
                    if (controlled is not null && d.Key != ShipKey.None && bot.KeyDecision != controlled.Decisions)
                    {
                        bot.KeyDecision = controlled.Decisions;
                        PressKey(world, bot, d.Key, cmdTick);
                        if (d.Key == ShipKey.Rocket) ad.Combat.RocketKeys++; // DIAG (temporary): BOTCOMBAT
                        else if (d.Key == ShipKey.Warp) ad.Combat.WarpKeys++;
                    }

                    if (bot.NewDecisionPending && sub == 0)
                    {
                        WeaponTypes oneShot = bot.Decision.Fire;
                        if (controlled is null && oneShot != WeaponTypes.None)
                            world.EnqueueCommand(PhysicsAdapter.WeaponFireCommand(bot.ShipSlot, cmdTick, oneShot, bot.Decision.LayMine));
                        bot.NewDecisionPending = false;
                    }

                    // A key ?botkey asked for, after the bot's own: the sim runs one key a tick (a mine beats a bomb beats a
                    // repel beats a gun beats the rest), so on a tick the bot fires too, the higher key wins and the report says.
                    if (bot.TestKey is { Tick: 0 })
                        PressTestKey(world, bot, cmdTick);
                }

                int eventsBefore = ad.EventCollector?.Events.Count ?? 0;
                long beforeTick = Stopwatch.GetTimestamp();
                world.Tick(1);
                ad.SplitSim += Stopwatch.GetTimestamp() - beforeTick;

                // What this tick's fire cost whom, for the bots to judge their enemies' energy by.
                WatchFight(ad, world, eventsBefore);

                // A bot's shot has to be advertised with the ship as it was on the tick of the shot, which only
                // this tick's snapshot still holds — so look at this tick's fires now, before the next tick.
                CaptureBotFires(ad, world, eventsBefore);
                ReportTestKeys(ad, world, eventsBefore);

                AskForBall(ad, arena, world);
            }
            ad.TickDebt -= steps; // what is left (normally 0) is how far the sim still trails the wall clock
            ad.StepsSum += steps;

            // Resolve the physics event stream (accumulated across this pump's ticks): deaths, the bots' ball catches
            // and throws, flag drops and goals, rebuild count.
            ProcessEvents(ad, arena, world);

            // Turrets: what damage they can still take (IBotTurrets.TryGetDamageLeft), and the destroyed ones removed
            // once their explosion has played.
            UpdateTurrets(ad, world);

            // Final reconcile: pull in any server ball change since the ticks so the sim ends matching truth.
            ReconcileBallToSim(ad, arena, world);

            // ---- Position SEND: per-bot ADAPTIVE rate, mirroring Continuum's own position-send logic
            //      (decompile sub_43C920). A fire goes out IMMEDIATELY (once) with the ship as it was on the tick
            //      of the shot; otherwise a bot sends at the base rate (Bots:SendInterval) while its velocity or
            //      facing changes, and backs off to 2x when they hold and 4x when nearly stopped — so bots look as
            //      responsive and as bandwidth-cheap as a real client. ----
            foreach (Bot bot in ad.Bots)
            {
                if (bot.FiredThisTick)
                {
                    SendBot(ad, bot, world, weapon: true); // weapon packet carries a position too
                    bot.FiredThisTick = false;         // consumed — the weapon is sent exactly once
                    continue;
                }

                if (bot.IsDead)
                    continue; // a corpse neither moves nor needs updates (it'll re-enter on respawn)

                ref readonly ShipState ship = ref world.Canonical.Ships[bot.ShipSlot];
                if (ship.ReportTick == 0)
                    continue; // not through a tick yet: nothing to report

                bool moved = !bot.HasSent
                          || ship.ReportVelocity.X != bot.LastSentVelocity.X
                          || ship.ReportVelocity.Y != bot.LastSentVelocity.Y
                          || ship.ReportDirection != bot.LastSentDirection;

                uint delay = ad.SendTicks; // base: moving/turning
                if (!moved)
                {
                    delay *= 2; // holding velocity/heading
                    if (Math.Abs(ship.ReportVelocity.X) < NearlyStoppedSpeed && Math.Abs(ship.ReportVelocity.Y) < NearlyStoppedSpeed)
                        delay *= 2; // nearly stopped → back off further (sub_43C920 does the same 2x/2x)
                }

                // Sent at once, as Continuum's client does: a warp or uncloak (the flash has to go out — the bot is
                // suddenly somewhere else), or a change of thrust.
                bool flashOwed = ship.ReportFlashTick != 0 && ship.ReportFlashTick != bot.LastSentFlashTick;
                bool thrustChanged = ship.ThrustChangedTick != bot.LastSentThrustChangeTick;
                if (flashOwed || thrustChanged || world.CurrentTick - bot.LastSentTick >= delay)
                    SendBot(ad, bot, world, weapon: false);
            }

            // PERF (temporary): end of the measured pump body — accumulate for the 1 Hz REWIND report.
            long pumpDelta = Stopwatch.GetTimestamp() - pumpStart;
            ad.PumpTimeSum += pumpDelta;
            if (pumpDelta > ad.PumpTimeMax)
                ad.PumpTimeMax = pumpDelta;
            ad.PumpSamples++;

            // ---- Health (NOT a diagnostic — keep): say so when the sim is refusing commands. ----
            // A refused command is bot steering that never happened or player input that never reached the
            // sim. The refusals arrive as PendingCommandsOverflow events (counted in ProcessEvents).
            if (world.CurrentTick - ad.LastHealthTick >= 100)
            {
                ad.LastHealthTick = world.CurrentTick;

                // Once a second is soon enough to notice that the arena's settings were changed (?setsettings, a
                // config reload): players get the new settings sent to them, and the sim has to switch with them.
                SyncSettings(ad, arena, world);

                ad.RefusedLastSecond = ad.RefusedCommands;
                if (ad.RefusedCommands > 0)
                {
                    _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena,
                        $"The bot sim refused {ad.RefusedCommands} command(s) in the last second — its command buffer is full, " +
                        $"so bots are not steering and player input is being lost. Raise Bots:MaxCommandsPerTick (now {ad.MaxCommandsPerTick}).");
                    ad.RefusedCommands = 0;
                }
            }

            // ---- Health (keep): say so when the sim cannot keep up with real time. ----
            if (ad.SkippedTicks > 0 && world.CurrentTick - ad.LastOverloadWarnTick >= OverloadWarnIntervalTicks)
            {
                ad.LastOverloadWarnTick = world.CurrentTick;
                _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena,
                    $"The bot sim cannot keep up with real time: {ad.SkippedTicks} tick(s) ({ad.SkippedTicks * MsPerSimTick} ms) written off " +
                    $"since the last warning, with {ad.Bots.Count} bot(s). Bots and their shots are running slow for players.");
                ad.SkippedTicks = 0;
            }

            // ---- Staleness histogram (configurable, for lane tuning): every Bots:LaneStatsInterval minutes. ----
            if (ad.StatsIntervalTicks > 0 && world.CurrentTick - ad.LastStatsTick >= ad.StatsIntervalTicks)
            {
                ad.LastStatsTick = world.CurrentTick;
                ReportStaleHistogram(ad, arena);
            }

            // ---- DIAG (temporary): how the bots fought over the last minute — to compare brains, difficulty and
            //      tuning (shots, hit rate, kills, deaths, energy per kill). ----
            if (world.CurrentTick - ad.LastCombatReportTick >= CombatReportTicks)
            {
                ad.LastCombatReportTick = world.CurrentTick;
                ReportBotCombat(ad, arena);
            }

            // ---- Saves mode: how late the rewinds were, against the switch point (Bots:SaveStatsInterval). ----
            if (ad.SaveStatsIntervalTicks > 0 && world.CurrentTick - ad.LastSaveStatsTick >= ad.SaveStatsIntervalTicks)
            {
                ad.LastSaveStatsTick = world.CurrentTick;
                ReportSaveSpacing(ad, arena, world);
            }

            // DIAG (temporary): once/sec, one line PER bot so we see the actual combatants (freq, target
            // freq, fire state) and how close enemy bullets get. fq==tgtFq would mean teammates (no hits).
            // nWpn is the nearest ENEMY bullet in px: near the ~18px hit box with no WeaponHit => collision
            // scan; never close => bullets never reach the ship (spawn/travel/aim). ~1/sec (100 ticks).
            // Only with Bots:Diagnostics on. (The first report after it is turned on covers all the time it was off.)
            if (ad.Diagnostics && world.CurrentTick - ad.LastDiagTick >= 100)
            {
                ad.LastDiagTick = world.CurrentTick;

                // DIAG/PERF (temporary): rollback activity + pump cost over the last SIM second (which is
                // now also a wall second, unless `behind`/`skipped` say the sim is trailing). rebuilds/s = how
                // many pumps rewound the lanes; refused/s = commands the sim refused (must be 0); maxLate =
                // the furthest behind the sim's own tick a real-player packet landed (0 = everything was on
                // time). pump = pumps this second / average ticks each ran / how long the pump body took,
                // average and worst (µs) — the LoadClient test's headline numbers. behind = ticks the sim
                // still owes the wall clock right now; skipped = ticks written off because it could not keep
                // up. Then reset the window.
                long freq = Stopwatch.Frequency;
                long pumpAvgUs = ad.PumpSamples > 0 ? ad.PumpTimeSum * 1_000_000 / freq / ad.PumpSamples : 0;
                long pumpMaxUs = ad.PumpTimeMax * 1_000_000 / freq;
                double stepsAvg = ad.PumpSamples > 0 ? (double)ad.StepsSum / ad.PumpSamples : 0;
                // nav = path searches this second / how many found no path / how many were cut off at the
                // search limit / the most tiles a SUCCESSFUL search examined (vs GridNavigation.MaxSearchExpansions).
                NavSearchStats nav = ad.Nav is GridNavigation grid ? grid.TakeSearchStats() : default;
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                    $"REWIND rebuilds/s={ad.RebuildCount} refused/s={ad.RefusedLastSecond} maxLate={ad.MaxStaleTicks}t ({ad.MaxStaleTicks * 10}ms) {RewindShape(ad)} pump={ad.PumpSamples}x{stepsAvg:0.0}t/{pumpAvgUs}us avg/{pumpMaxUs}us max behind={ad.TickDebt}t skipped={ad.SkippedTotal}t bricks={world.Canonical.ActiveBrickCount} wpnFix[players +{ad.WeaponCorrections[0]}/-{ad.WeaponCorrections[1]}/~{ad.WeaponCorrections[2]} bots +{ad.WeaponCorrections[3]}/-{ad.WeaponCorrections[4]}/~{ad.WeaponCorrections[5]}] ms/s[drain={ad.SplitDrain * 1000 / freq} think={ad.SplitThink * 1000 / freq} ctrl={ad.SplitControl * 1000 / freq} sim={ad.SplitSim * 1000 / freq} total={ad.PumpTimeSum * 1000 / freq}] nav={nav.Searches}/{nav.Failed}/{nav.CutOff}/{nav.MostExaminedBySuccess} think={ad.ThinkTicks}t send={ad.SendTicks}t bots={ad.Bots.Count}");
                ad.RebuildCount = 0;
                ad.MaxStaleTicks = 0;
                System.Array.Clear(ad.WeaponCorrections);
                ad.PumpTimeSum = 0;
                ad.PumpTimeMax = 0;
                ad.PumpSamples = 0;
                ad.StepsSum = 0;
                ad.SplitDrain = ad.SplitThink = ad.SplitSim = ad.SplitControl = 0;

                // The per-bot CBT/DMG/NAV/MAP dump is for debugging a handful of bots — it's heavy (MAP alone
                // is 9 lines × bots) and would swamp + skew a load test, so skip it past a small count. The
                // REWIND/LANESTATS lines above (the load-test metrics) always print.
                foreach (Bot bot in ad.Bots)
                {
                    if (ad.Bots.Count > 8)
                        break;
                    ID id = new(bot.Player.Id);
                    ref readonly ShipState s = ref world.Canonical.Ships[bot.ShipSlot];
                    bool hasTgt = world.TryGetClosestEnemy(id, out EntityLocation tgt);
                    int distTiles = hasTgt ? (int)(System.Math.Sqrt(tgt.DistanceSquared) / 16000) : -1;
                    bool hasWpn = world.TryGetClosestThreat(id, out EntityLocation wpn);
                    long wpnPx = hasWpn ? (long)(System.Math.Sqrt(wpn.DistanceSquared) / 1000) : -1;
                    // rr = current rotation rate the engine uses; ir = the arena's InitialRotation setting.
                    // If rr/ir are far below your zone's Rotation setting, the sim is reading a low value
                    // (settings/parse); if they match it but turning still looks slow, it's the rotation
                    // rate calibration or the sim-pump size, not the value.
                    _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                        $"CBT {bot.Player.Name} fq={s.Frequency} tile=({s.Coordinates1000.X / 16000},{s.Coordinates1000.Y / 16000}) rot={s.Rotation}->{bot.Decision.Rotation} thr={bot.Decision.ThrustOn} rev={bot.Decision.ThrustReverse} vel=({s.Velocity.X},{s.Velocity.Y}) rad={s.Radius} rr={s.RotationRateCurrent} nav={bot.Nav.LastResult}/{bot.Nav.LastPathLen} ball={bot.Decision.BallAction} tgtFq={(hasTgt ? tgt.Frequency : -1)} dist={distTiles}t");

                    // DMG diag (temporary): weapon-damage debugging. energy = current/max; nearWpn = nearest
                    // ENEMY weapon in px (ship hit box ~18px, so < ~20 means it should be connecting);
                    // bombDmg/bulletDmg = the sim's ArenaSettings damage the hit code actually uses. If those
                    // are 0 the sim got a zero-damage settings blob (feed bug) and no hit can hurt; if they're
                    // non-zero and energy stays pinned at max while nearWpn goes small, hits land but damage
                    // is being blocked/reset.
                    _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                        $"DMG {bot.Player.Name} energy={s.Energy1000 / 1000}/{s.EnergyMax} nearWpn={wpnPx}px bombDmg={world.Canonical.GameSettings.arenas.BombDamageLevel} bulletDmg={world.Canonical.GameSettings.arenas.BulletDamageLevel}");

                    // NAV diag: pinpoint why pathing fails. selfR/goalR = nav region ids (-1 => that tile is
                    // itself nav-blocked, i.e. sits in an inflated-wall/door tile). conn = the two regions link
                    // through the region graph. stats = regions/portals/blockedTiles — a blockedTiles count that
                    // is a large fraction of the 1,048,576-tile map means wall inflation is closing gaps that
                    // ships can actually fly through (the prime suspect for a stuck bot on a small map).
                    if (ad.Nav is not null)
                    {
                        TileCoord selfT = NavGeometry.ToTile(s.Coordinates1000.X / 1000, s.Coordinates1000.Y / 1000);
                        int selfR = ad.Nav.GetRegion(selfT);
                        int goalR = -2; bool conn = false; TileCoord goalT = default;
                        if (world.TryGetNearestGoal(s.Coordinates1000, s.Frequency, out Point gp))
                        {
                            goalT = NavGeometry.ToTile(gp.X / 1000, gp.Y / 1000);
                            goalR = ad.Nav.GetRegion(goalT);
                            conn = ad.Nav.AreConnected(selfT, goalT, world.CurrentTick);
                        }
                        NavStats st = ad.Nav.Stats;
                        _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                            $"NAV {bot.Player.Name} selfTile=({selfT.X},{selfT.Y}) selfR={selfR} goalTile=({goalT.X},{goalT.Y}) goalR={goalR} conn={conn} aim=({bot.Nav.LastAim.X},{bot.Nav.LastAim.Y}) stats={st.RegionCount}/{st.PortalCount}/{st.BlockedTiles}");

                        // MAP diag: the SIM's actual collision tiles around the bot (ground truth for the wedge).
                        // '@'=bot, '.'=empty, '#'=solid wall, 'd'=door, 'G'=goal, 'S'=safe, 'F'=flag, 'o'=fly-over,
                        // 'w'=wormhole. If '#' sits diagonally adjacent to '@', the ship's radius box overlaps it
                        // and blocks BOTH axes toward it — a wedge a centre-line probe can't see.
                        LevelArray lvl = world.Canonical.Level;
                        for (int dy = -4; dy <= 4; dy++)
                        {
                            char[] rowc = new char[15];
                            for (int dx = -7; dx <= 7; dx++)
                            {
                                int tx = selfT.X + dx, ty = selfT.Y + dy;
                                char c;
                                if (dx == 0 && dy == 0) c = '@';
                                else if ((uint)tx >= 1024 || (uint)ty >= 1024) c = ' ';
                                else c = lvl.GetTile(tx, ty) switch
                                {
                                    TileTypes.Empty => '.',
                                    TileTypes.GoalTile => 'G',
                                    TileTypes.SafeTile => 'S',
                                    TileTypes.FlagTile => 'F',
                                    TileTypes.WormHole => 'w',
                                    >= TileTypes.DoorTileVertical162 and <= TileTypes.DoorTileHorizontal169 => 'd',
                                    >= TileTypes.FlyOverTile1 and <= TileTypes.InvisibleAfterFlyUnder => 'o',
                                    _ => '#',
                                };
                                rowc[dx + 7] = c;
                            }
                            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, $"MAP {bot.Player.Name} y={selfT.Y + dy} {new string(rowc)}");
                        }
                    }
                }

                // DIAG (temporary): ball seed/pickup/location. inUse=false => not seeded (bots see no ball);
                // carrier=-1 => loose; compare simTile to srv to spot a mirror/location mismatch.
                if (ad.Balls is not null)
                {
                    WorldState wc = world.Canonical;
                    int bslot = ad.SimBallSlot;
                    bool inUse = bslot >= 0 && (uint)bslot < (uint)wc.MaxBalls && wc.BallSlotInUse[bslot];
                    // Carrier + the goal THAT carrier's freq is told to score in. If goal=(-1,-1) the freq has
                    // no scorable goal (mode/ownership issue); if two opposing-freq carriers show the SAME goal
                    // tile, ownership isn't splitting by side (mode 0, or goals both one side of the x=512 line).
                    int carrier = -1, carrierFq = -1, goalTx = -1, goalTy = -1, hold = -1;
                    if (inUse && wc.TryGetBallCarrierSlot(bslot, out int cs))
                    {
                        ref readonly ShipState cShip = ref wc.Ships[cs];
                        carrier = cShip.ID.Int;
                        carrierFq = cShip.Frequency;
                        hold = cShip.BallCarryTimeLeft; // ticks before the sim auto-throws — the "shoot before this hits 0" signal
                        if (world.TryGetNearestGoal(cShip.Coordinates1000, cShip.Frequency, out Point cg))
                        { goalTx = cg.X / 16000; goalTy = cg.Y / 16000; }
                    }
                    int bx = inUse ? wc.Balls[bslot].Coordinates1000.X / 16000 : -1;
                    int by = inUse ? wc.Balls[bslot].Coordinates1000.Y / 16000 : -1;
                    string srv = ad.Balls.TryGetBallData(arena, 0, out BallData sbd) ? $"{sbd.State}@({sbd.X / 16},{sbd.Y / 16})" : "none";
                    _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                        $"BALL slot={bslot} inUse={inUse} simTile=({bx},{by}) carrier={carrier} carrierFq={carrierFq} hold={hold} goal=({goalTx},{goalTy}) srv={srv}");
                }
            }

            return true;
        }

        // Runs each live bot's AI once (the THINK cadence), storing a decision that every sim-pump then
        // executes until the next Think — so a slower AI rate still yields smooth, rate-limited motion. Flags a
        // fresh decision so the pump performs its one-shot actions (fire / kick) exactly once. Dead/entering
        // bots are skipped and zeroed. Also refreshes the nav overlay. Runs on the arena thread.
        private void ThinkAllBots(ArenaData ad, Arena arena, ReplayController world)
        {
            if (ad.Nav is not null)
            {
                // Doors: what is open now, when they last changed, and the arena's own Door:DoorDelay and
                // Door:DoorMode — a fixed mode (0-255) means a closed door never opens, so nav must treat it
                // as a wall rather than as somewhere to wait.
                WorldState canonical = world.Canonical;
                // DoorDelay is signed in the settings; a negative delay counts as 0, as in the physics' own door step.
                ad.Nav.UpdateDoors(canonical.DoorOpenBitmask, canonical.LastDoorSwitchTick,
                    (uint)Math.Max((short)0, canonical.GameSettings.arenas.DoorDelay), doorsCycle: canonical.GameSettings.arenas.DoorMode < 0);
                ad.Nav.PruneExpiredBricks(world.CurrentTick);
            }

            BallData serverBall = default;
            bool haveBall = ad.Balls is not null
                && ad.Balls.TryGetBallData(arena, 0, out serverBall)
                && serverBall.State is BallState.OnMap or BallState.Carried;
            BallWatch? ballGame = SeeBallGame(ad, world);

            foreach (Bot bot in ad.Bots)
            {
                // The bot's carried-flag count reaches the sim as a COMMAND when the server's flag game says
                // it changed (Callback_FlagGain / Callback_FlagLost → DrainFlagChanges). This is only the
                // safety net behind that: the sim also changes the count itself when it applies a death ruling
                // (PlayerDeath), and a command can be refused when the sim's command buffer is full. So if the
                // two have drifted apart, say so again — through the command stream, never by writing the lane
                // directly: a direct write exists in one lane only and the next rollback rebuild throws it away.
                // TODO(threading): ICarryFlagGame (CarryFlags.cs) has no OnArenaThread assertion, unlike IBalls,
                // so calling it from this arena-thread pump is not yet verified thread-safe. It is null (skipped)
                // in the combat/ball arenas used for testing; verify before running bots in a carry-flag arena.
                if (ad.CarryFlags is not null)
                {
                    int serverCount = ad.CarryFlags.GetFlagCount(bot.Player);
                    if (world.Canonical.Ships[bot.ShipSlot].FlagCount != (uint)Math.Max(0, serverCount))
                        world.EnqueueCommand(PhysicsAdapter.FlagCountCommand(bot.ShipSlot, world.CurrentTick + 1, serverCount));
                }

                ref readonly ShipState s = ref world.Canonical.Ships[bot.ShipSlot];
                bot.IsDead = s.DeathRemainingTimer > 0 || s.EnterDelayRemaining > 0;
                if (bot.IsDead)
                {
                    bot.Decision = default;
                    bot.NewDecisionPending = false;
                    continue;
                }

                BotContext context = new()
                {
                    World = world,
                    Navigation = ad.Nav!, // non-null whenever World is (both built in EnsureWorld)
                    ShipSlot = bot.ShipSlot,
                    SelfId = new ID(bot.Player.Id),
                    CurrentTick = world.CurrentTick,
                    Agent = bot.Nav,
                    Ball = haveBall ? BuildBallView(bot, world, ad.SimBallSlot, in serverBall) : default,
                    Watch = ad.Watch,
                    Game = ballGame,
                };
                bot.Ball = context.Ball; // reused by the per-tick Control calls until the next Think
                bot.Decision = bot.Brain.Think(in context);
                bot.NewDecisionPending = true; // one-shot actions (fire / kick) consumed by the next pump
            }
        }

        // Broadcasts one bot through the server's normal position path (relayed to / extrapolated by clients
        // exactly like a real player), built the way Continuum's client builds its packet: from the sim's
        // snapshot of the ship taken after its input each tick (ShipState.Report*). When weapon=true, sends the
        // pending shot with the ship as it was on the tick of the shot and the weapon word the sim built for it,
        // with the packet's Time backdated to that tick (→ C2SLatency, so a traveling weapon fast-forwards to our
        // sim). Otherwise sends the last tick's snapshot. Runs on the arena thread.
        private void SendBot(ArenaData ad, Bot bot, ReplayController world, bool weapon)
        {
            // The sim's current tick is "now" less whatever the sim still owes the wall clock (normally 0).
            // Packet times are stamped from that, so a client places the bot at the moment the sim state
            // actually describes.
            ServerTick simNow = ServerTick.Now - (uint)Math.Max(0, ad.TickDebt);

            ref readonly ShipState ship = ref (weapon ? ref bot.FireShip : ref world.Canonical.Ships[bot.ShipSlot]);

            // Bit 7 says nothing about the ship's velocity or facing has changed since its last packet (and is always
            // set for a ship riding a turret) — the same test that backs the send rate off.
            bool idle = ship.ReportAttached
                || (bot.HasSent
                    && ship.ReportVelocity.X == bot.LastSentVelocity.X
                    && ship.ReportVelocity.Y == bot.LastSentVelocity.Y
                    && ship.ReportDirection == bot.LastSentDirection);

            // The flash bit is one-shot: in the first packet after the ship warped or uncloaked. It is also what makes
            // the server relay that packet to everyone, so nobody is left watching the bot where it used to be.
            bool flash = ship.ReportFlashTick != 0 && ship.ReportFlashTick != bot.LastSentFlashTick;

            C2S_PositionPacket pos = PhysicsAdapter.ToPositionPacket(in ship, weapon, bot.FireWord, flash, idle);
            uint reportTick = weapon ? bot.FireTick : ship.ReportTick;
            uint age = world.CurrentTick > reportTick ? world.CurrentTick - reportTick : 0u;
            pos.Time = simNow - age;

            bot.HasSent = true;
            bot.LastSentVelocity = ship.ReportVelocity;
            bot.LastSentDirection = ship.ReportDirection;
            bot.LastSentFlashTick = ship.ReportFlashTick;
            bot.LastSentThrustChangeTick = world.Canonical.Ships[bot.ShipSlot].ThrustChangedTick;
            bot.LastSentTick = world.CurrentTick;

            ExtraPositionData extra = PhysicsAdapter.ToExtraPositionData(in ship);
            pos.SetChecksum();
            _game.FakePosition(bot.Player, ref pos, ref extra);
        }

        // The keys a per-tick brain may press on any tick: the guns and bombs, whose real rate the sim's fire delay
        // and energy govern. Every other key (items) is pressed once per decision.
        private static bool IsGunOrBomb(WeaponTypes weapon)
            => weapon is WeaponTypes.Bullet or WeaponTypes.BouncingBullet or WeaponTypes.Bomb or WeaponTypes.ProximityBomb;

        // DIAG (temporary): one BOTCOMBAT line for the window just ended, then a fresh window. hit% = hits per shot
        // (a bomb whose blast reaches two ships counts twice); per bot-min divides by the bots now in the arena;
        // energy/kill = the energy all bot shots cost ÷ bot kills.
        private void ReportBotCombat(ArenaData ad, Arena arena)
        {
            BotCombatStats c = ad.Combat;
            double minutes = CombatReportTicks / 6000.0;
            int bots = Math.Max(1, ad.Bots.Count);
            string bulletRate = c.BulletShots > 0 ? $"{100.0 * c.BulletHits / c.BulletShots:0.0}%" : "-";
            string bombRate = c.BombShots > 0 ? $"{100.0 * c.BombHits / c.BombShots:0.0}%" : "-";
            string energyPerKill = c.Kills > 0 ? $"{c.EnergySpent1000 / 1000 / c.Kills}" : "-";

            // How the per-tick brains' shots are landing against the worked-out chance (1 = as expected), averaged
            // over the bots: what they now weigh their gun and bomb keys by.
            double gunFactor = 0, bombFactor = 0;
            int recorded = 0;
            foreach (Bot bot in ad.Bots)
            {
                if (bot.Brain is ITickControlledBrain controlled)
                {
                    gunFactor += controlled.Hits.Factor(WeaponTypes.Bullet);
                    bombFactor += controlled.Hits.Factor(WeaponTypes.Bomb);
                    recorded++;
                }
            }
            string factors = recorded > 0 ? $"{gunFactor / recorded:0.00}/{bombFactor / recorded:0.00}" : "-";

            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                $"BOTCOMBAT window={CombatReportTicks / 100}s bots={ad.Bots.Count} " +
                $"bullets={c.BulletShots} hit={c.BulletHits} ({bulletRate}) bombs={c.BombShots} hit={c.BombHits} ({bombRate}) other={c.OtherShots} " +
                $"kills={c.Kills} deaths={c.Deaths} per bot-min: kills={c.Kills / minutes / bots:0.00} deaths={c.Deaths / minutes / bots:0.00} " +
                $"energy/kill={energyPerKill} odds gun/bomb={factors} " +
                $"items thor={c.Thors} burst={c.Bursts} decoy={c.Decoys} mine={c.Mines} repel={c.Repels} rocket={c.RocketKeys} " +
                $"portal={c.Portals} warp={c.WarpKeys} brick={c.Bricks} greens={c.Greens}");
            ad.Combat = default;
        }

        // Passes the tick just run on to the arena's FightWatch: its hits, then the world as it stands. Runs on the arena
        // thread, inside the pump.
        private static void WatchFight(ArenaData ad, ReplayController world, int firstEvent)
        {
            if (ad.Watch is not FightWatch watch)
                return;

            if (ad.EventCollector is PhysicsEventCollector collector)
                for (int i = firstEvent; i < collector.Events.Count; i++)
                    if (collector.Events[i] is { Kind: EventKind.WeaponHit } hit)
                        watch.Hurt(world, hit.PrimaryId, hit.SecondaryId, hit.IntB);

            watch.Observe(world);
        }

        // Looks at the events of the tick just run for shots fired by bots (FireCommitted: the bot's fire key
        // went through). The weapon packet has to describe the ship as it was on that tick — what Continuum's
        // client would have sent then — and only this tick's snapshot still has that, so it is copied now. The
        // packet itself goes out at the end of the pump — unless the bot fires again within the same pump (a per-tick
        // brain can, when the pump runs more ticks than the fire delay), in which case the earlier shot goes out
        // now so it is not overwritten. Runs on the arena thread, inside the pump.
        private void CaptureBotFires(ArenaData ad, ReplayController world, int firstEvent)
        {
            PhysicsEventCollector? collector = ad.EventCollector;
            if (collector is null)
                return;

            List<EventSink.Entry> events = collector.Events;
            for (int i = firstEvent; i < events.Count; i++)
            {
                EventSink.Entry e = events[i];
                if (e.Kind != EventKind.FireCommitted)
                    continue;

                Bot? shooter = FindBot(ad, e.PrimaryId.Int);
                if (shooter is null)
                    continue;

                // DIAG (temporary): the BOTCOMBAT line's shots and the energy they cost.
                WeaponTypes firedType = (WeaponTypes)(e.IntA & 0x1F); // the weapon word's type bits
                if (firedType is WeaponTypes.Bullet or WeaponTypes.BouncingBullet)
                    ad.Combat.BulletShots++;
                else if (firedType is WeaponTypes.Bomb or WeaponTypes.ProximityBomb or WeaponTypes.Thor)
                    ad.Combat.BombShots++;
                else
                    ad.Combat.OtherShots++;
                switch (firedType)
                {
                    case WeaponTypes.Thor: ad.Combat.Thors++; break;
                    case WeaponTypes.Burst: ad.Combat.Bursts++; break;
                    case WeaponTypes.Decoy: ad.Combat.Decoys++; break;
                    case WeaponTypes.Repel: ad.Combat.Repels++; break;
                    case WeaponTypes.Bomb or WeaponTypes.ProximityBomb when (e.IntA & 0x8000) != 0: ad.Combat.Mines++; break;
                }
                ad.Combat.EnergySpent1000 += world.Canonical.GetFireEnergyCost1000(shooter.ShipSlot, firedType);

                // The brain's record of its shots, which it weighs its gun and bomb keys by (it ignores other types).
                if (shooter.Brain is ITickControlledBrain recorded)
                    recorded.Hits.Fired(firedType);

                ref readonly ShipState ship = ref world.Canonical.Ships[shooter.ShipSlot];
                if (ship.ReportAttachTick != 0)
                    continue; // Continuum sends nothing on the tick it attaches, and never advertises a shot fired then

                if (shooter.FiredThisTick)
                    SendBot(ad, shooter, world, weapon: true); // the earlier shot of this pump, before it is replaced

                shooter.FireShip = ship;
                shooter.FireWord = (ushort)e.IntA;
                shooter.FireTick = e.Tick;
                shooter.FiredThisTick = true;
            }
        }

        // OPS/DIAG: dumps the real-player packet-staleness distribution (how late arriving packets were) as a
        // CUMULATIVE curve over fixed time slices, then resets it. The CDF directly answers lane-placement: the
        // "<=Nt" value is the share of packets a deepest-lane-at-N would catch, and "beyond" is the share staler
        // than the current horizon (clamped — those risk dropping, so widen the horizon if it's non-trivial).
        // Current lanes are printed alongside so an op can line them up against the curve. Example read: if
        // "<=70t=96%" then a 70-tick horizon serves 96% and 4% are clamped; the steepest rise shows the mode.
        private void ReportStaleHistogram(ArenaData ad, Arena arena)
        {
            long total = 0;
            foreach (long c in ad.StaleBuckets)
                total += c;

            StringBuilder sb = new();
            sb.Append($"LANESTATS window={ad.StatsIntervalTicks / 6000}min total={total} slice={ad.StatsBucketTicks}t horizon={ad.Lanes[^1]}t {RewindShape(ad)}");
            if (total > 0)
            {
                long cum = 0;
                int full = ad.StaleBuckets.Length - 1; // all but the overflow bucket
                sb.Append(" cdf:");
                for (int i = 0; i < full; i++)
                {
                    cum += ad.StaleBuckets[i];
                    uint upper = (uint)(i + 1) * ad.StatsBucketTicks;
                    sb.Append($" <={upper}t={100.0 * cum / total:0.0}%");
                }
                long over = ad.StaleBuckets[full];
                sb.Append($" beyond={100.0 * over / total:0.0}%(clamped)");
            }
            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, sb.ToString());
            System.Array.Clear(ad.StaleBuckets);
        }

        // OPS: saves mode's report on its switch point (ReplayController.TakeSaveSpacingReport, which starts over each time).
        // One SAVESTATS line: the rewinds in the window, their lateness percentiles, how many were later than the switch
        // point (each rewound to a sparse save), what the spacing cost in replayed ticks, and the switch point that would
        // have covered Bots:SaveRetuneCoverage % of them. With the re-tune off, a warning when the switch point is too
        // shallow for that share and a note when it could be clearly shallower — the value to set is in the message. With
        // the re-tune on, the server moves it itself (and logs each move).
        private void ReportSaveSpacing(ArenaData ad, Arena arena, ReplayController world)
        {
            SaveSpacingReport r = world.TakeSaveSpacingReport(ad.SaveCoverage);
            SaveSpacing s = world.SaveSpacing;
            string tuning = !s.IsMixed ? "" : ad.AutoTuneSaves ? $" re-tuned every {ad.SaveRetuneMinutes}min" : " fixed";
            if (r.Rebuilds == 0)
            {
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                    $"SAVESTATS window={r.Ticks / 6000.0:0.#}min rewinds=0 saves=[{SaveShape(world)}]{tuning} count={world.SaveCount} horizon={world.MaxDelay}t");
                return;
            }

            double laterPct = 100.0 * r.LaterThanDenseDepth / r.Rebuilds;
            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                $"SAVESTATS window={r.Ticks / 6000.0:0.#}min rewinds={r.Rebuilds} late p50={r.Lateness50}t p90={r.Lateness90}t " +
                $"p95={r.Lateness95}t p99={r.Lateness99}t max={r.MaxLateness}t switch={(s.IsMixed ? r.DenseDepth : 0)}t " +
                $"later={r.LaterThanDenseDepth}({laterPct:0.0}%) replay={(double)r.ReplayedTicks / r.Rebuilds:0.0}t/rewind " +
                $"spacing={(double)r.ExtraReplayedTicks / r.Rebuilds:0.0}t/rewind suggest={r.SuggestedDenseDepth}t@{ad.SaveCoverage}% " +
                $"saves=[{SaveShape(world)}]{tuning} count={world.SaveCount} horizon={world.MaxDelay}t");

            if (ad.AutoTuneSaves)
                return;
            if (!s.IsMixed)
            {
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                    $"Rollback saves: a switch point of {r.SuggestedDenseDepth} ticks would have covered {ad.SaveCoverage}% of rewinds " +
                    $"(Bots:SaveDenseDepth with Bots:SaveSparseInterval, and Bots:SaveRetuneInterval to keep it there).");
            }
            else if (laterPct > 100 - ad.SaveCoverage)
            {
                _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena,
                    $"Rollback saves: {laterPct:0.0}% of rewinds were later than the switch point of {r.DenseDepth} ticks " +
                    $"(it should leave at most {100 - ad.SaveCoverage}%): set Bots:SaveDenseDepth to {r.SuggestedDenseDepth}, " +
                    $"or let the server tune it (Bots:SaveRetuneInterval).");
            }
            else if (r.SuggestedDenseDepth + (uint)SaveSpacingAutoTuneOptions.Default.FlexTicks < r.DenseDepth)
            {
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                    $"Rollback saves: a switch point of {r.SuggestedDenseDepth} ticks would still have covered {ad.SaveCoverage}% of " +
                    $"rewinds (it is {r.DenseDepth}): Bots:SaveDenseDepth could be lowered, holding fewer saves.");
            }
        }

        // "every 5t to 50t, then every 25t" / "every 5t".
        private static string SaveShape(ReplayController world)
        {
            SaveSpacing s = world.SaveSpacing;
            return s.IsMixed ? $"every {s.Interval}t to {s.DenseDepth}t, then every {s.SparseInterval}t" : $"every {s.Interval}t";
        }

        // How this arena rewinds, for the log lines: its lanes, or its saves.
        private static string RewindShape(ArenaData ad)
            => ad.World is { SaveInterval: > 0 } world ? $"saves=[{SaveShape(world)}]" : $"lanes=[{string.Join(",", ad.Lanes)}]";

        // Gives the sim the zone's door and green seeds whenever they change (and once when the world is new).
        //
        // In the random door modes (Door:DoorMode -1 / -2) which doors are open is rolled from a seed, every
        // Door:DoorDelay ticks counted from the moment the seed was issued. Every client is sent that seed and
        // that moment by the Security module and works the doors out for itself; the server never says "door
        // 3 is open". So the sim has to be given the same two numbers, or it rolls different doors from the
        // ones on players' screens — and a bot flies through a door every player sees shut.
        //
        // The seed's moment is on the wall clock; the sim's tick for it comes from the same mapping as
        // real-player packets (see DrainPositionInputs): `now` is sim tick CurrentTick + TickDebt. The sim
        // takes the seeds as a command stamped with that tick, like every other fact it is fed: every
        // rollback lane applies them at the same tick, and if the sim has already gone past it (it always
        // has, by a pump or so) it rewinds and re-rolls the doors from there. A world built part-way through
        // the zone's seed minute is further behind than it can rewind; it catches the door schedule up
        // instead, and lands on the doors the players already see.
        //
        // The same seeds are handed over a second time when the sim has had to write ticks off (see
        // ArenaTimer_Pump). Writing off W ticks moves every wall-clock moment W ticks earlier on the sim's
        // clock, the seed's included, so the sim's doors would otherwise switch W ticks late until the next
        // seed came. That second hand-over has to go in as a catch-up rather than a rewind — a rewind would
        // replay the first hand-over too, at its old tick, straight after and undo it — so it waits until
        // the seed's tick is further back than the sim can rewind, which is at most the rollback horizon.
        // If catching up shuts a door on a bot, the sim throws the bot out of it (a WarpFlash, handled in
        // ProcessEvents like any other).
        // Runs on the arena thread (inside the pump).
        private void SyncSeeds(ArenaData ad, Arena arena, ReplayController world, ServerTick now)
        {
            ZoneSeeds? seeds = _seeds;
            if (seeds is null)
                return;

            int age = now - seeds.Timestamp; // ticks since the seeds took effect
            long seedTick = Math.Max(0, (long)world.CurrentTick + ad.TickDebt - age);

            bool isNew = !ReferenceEquals(seeds, ad.SeedsApplied);
            if (!isNew)
            {
                bool slipped = ad.SkippedTotal != ad.SeedsAppliedAtSkipped;
                if (!slipped || world.CurrentTick - seedTick <= world.MaxDelay)
                    return;
            }

            // Refused only when the sim's command buffer is full — the pump's health check says so, and
            // this is tried again next pump.
            if (!world.SetSeeds(unchecked((int)seeds.Green), unchecked((int)seeds.Door), (uint)seedTick))
                return;

            ad.SeedsApplied = seeds;
            ad.SeedsAppliedAtSkipped = ad.SkippedTotal;

            _logManager.LogA(LogLevel.Drivel, nameof(BotsModule), arena,
                $"Bot sim given the zone's seeds{(isNew ? "" : " again (the sim had skipped ticks)")}: green={seeds.Green:X}, door={seeds.Door:X}, timestamp={(uint)seeds.Timestamp:X} ({age} ticks ago).");
        }

        // Hands the sim the bricks the server's brick module has placed since the last pump, and lets go of the
        // ones that have expired. Runs on the arena thread (inside the pump).
        private void DrainBrickInputs(ArenaData ad, Arena arena, ReplayController world, ServerTick now)
        {
            uint simNow = world.CurrentTick;

            // Same clock mapping as real-player packets (see DrainPositionInputs): the wall-clock moment `now`
            // is sim tick simNow + TickDebt, so a brick stamped `age` ticks ago was laid at that minus age.
            long simTickOfNow = (long)simNow + ad.TickDebt;
            long oldestTick = (long)simNow - world.MaxDelay + 1; // the deepest lane can still take this tick
            int brickTime = world.Canonical.GameSettings.arenas.BrickTime;
            int fed = 0;

            while (ad.BrickInputs.TryDequeue(out BrickData brick))
            {
                // The brick module stamps each brick with the server time it was laid (clients start it from
                // that same stamp). It is usually a tick or two old by now; it can also be a tick or two in the
                // FUTURE (the module nudges the stamp forward to keep them unique), which simply queues it.
                int age = now - (ServerTick)brick.StartTime;
                long laidTick = simTickOfNow - age;

                // A brick laid longer ago than the sim can rewind to — in practice one that was already
                // standing when this arena's sim was created — goes in at the oldest tick there is, and the
                // command says how much of its life is already gone so it expires with the real one.
                long applyTick = Math.Max(laidTick, oldestTick);
                int alreadyOld = (int)(applyTick - laidTick);
                if (alreadyOld > brickTime)
                    continue; // it has already expired everywhere

                if (ad.ActiveBricks.Count >= world.Canonical.MaxBricks - 2)
                {
                    // The sim's brick table is full. More bricks standing at once than a client will show.
                    if (!ad.WarnedBricksFull)
                    {
                        ad.WarnedBricksFull = true;
                        _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena,
                            $"The bot sim's brick table is full ({ad.ActiveBricks.Count} bricks); further bricks are not being simulated, so bots will not collide with them.");
                    }
                    continue;
                }

                int externalId = PhysicsAdapter.BrickExternalId(in brick);
                int slot = world.GetOrAllocateBrickSlot(new ID(externalId));
                world.EnqueueCommand(PhysicsAdapter.BrickAddCommand(slot, (uint)applyTick, in brick, alreadyOld));

                // Bots plan around it straight away, with its real extent and its real expiry. (Fed from here
                // rather than from the sim's BrickPlaced event: a real player's brick arrives late, is applied
                // inside a rollback rebuild, and the sim does not re-announce what happens in there.)
                uint expireTick = (uint)(laidTick + brickTime + 1);
                ad.ActiveBricks.Add((externalId, expireTick));
                ad.Nav?.AddBrick(new TileCoord(brick.X1, brick.Y1), new TileCoord(brick.X2, brick.Y2), expireTick);
                ad.BallBricks.Add((brick, expireTick));
                fed++;
            }
            if (fed > 0)
                UpdateBallBricks(ad);
            DropOldBallBricks(ad, simNow);

            if (fed > 0)
                _logManager.LogA(LogLevel.Drivel, nameof(BotsModule), arena,
                    $"Gave the bot sim {fed} brick(s); it now tracks {ad.ActiveBricks.Count}.");

            // Let go of bricks that have expired. The sim removes the brick itself when its time is up; what
            // has to be released is the ID → slot mapping, or the allocator runs out of slots. (The controller
            // holds a released mapping for one more horizon, until no lane can still be asked about it.)
            for (int i = ad.ActiveBricks.Count - 1; i >= 0; i--)
            {
                if ((int)(simNow - ad.ActiveBricks[i].ExpireTick) <= 0)
                    continue;

                world.ReleaseBrickSlot(new ID(ad.ActiveBricks[i].ExternalId));
                ad.ActiveBricks[i] = ad.ActiveBricks[^1];
                ad.ActiveBricks.RemoveAt(ad.ActiveBricks.Count - 1);
                ad.WarnedBricksFull = false;
            }
        }

        // Tells the sim the new flag count of every bot the server's flag game reported a change for since the
        // last pump. As a command, so that it is part of the timeline every rollback rebuild replays.
        private void DrainFlagChanges(ArenaData ad, ReplayController world)
        {
            while (ad.FlagChanges.TryDequeue(out Player? player))
            {
                if (ad.CarryFlags is null)
                    continue;

                Bot? bot = FindBot(ad, player.Id);
                if (bot is null)
                    continue; // not one of ours, or already gone

                world.EnqueueCommand(PhysicsAdapter.FlagCountCommand(
                    bot.ShipSlot, world.CurrentTick + 1, ad.CarryFlags.GetFlagCount(player)));
            }
        }

        // Drains the mainloop's position feed into the sim. Runs on the arena thread (inside the pump), so
        // it is the correct place for the GetOrAllocateShipSlot / EnqueueCommand that touch the world; the
        // callback that produced these entries cannot do that from its own (possibly different) thread.
        private void DrainPositionInputs(ArenaData ad, Arena arena, ReplayController world, ServerTick now)
        {
            uint simNow = world.CurrentTick;

            // The sim clock follows the wall clock, trailing it by TickDebt ticks at this instant (the pump is
            // about to repay them). So the wall-clock moment `now` corresponds to sim tick simNow + TickDebt,
            // and a moment `age` ticks ago corresponds to simNow + TickDebt - age.
            long simTickOfNow = (long)simNow + ad.TickDebt;
            long oldestTick = (long)simNow - world.MaxDelay + 1; // the deepest lane can still take this tick

            // Who may be kept from whom (a match from everyone outside it), as the Game module asks for each player it
            // sends a position to. The bots are sent none, so it is asked for them here.
            ImmutableArray<IPlayerPositionAdvisor> advisors = arena.GetAdvisors<IPlayerPositionAdvisor>();

            while (ad.PositionInputs.TryDequeue(out PositionInput input))
            {
                // Rewind: the packet describes where the player was at packet.Time (a ServerTick synced to the
                // server clock), which is in the past by its network latency. Stamp the command at the SIM
                // tick that moment corresponds to. If the sim has not run that tick yet (a low-latency packet,
                // newer than the sim's current tick) it is simply queued and applied in order — no rewind. If
                // the sim is already past it, the command lands in the past and the controller rolls the
                // affected lanes forward, resolving the player's shots/position against where they ACTUALLY
                // were when they acted. `age` is in 10 ms ticks (= sim ticks) and is measured against the same
                // `now` the sim clock was just advanced to, so queue delay is accounted for.
                int age = now - input.Packet.Time;
                if (age < 0)
                    age = 0; // packet timestamped ahead of us (clock skew) — treat as current

                // How far behind the sim's CURRENT tick the command lands: what the rollback lanes see. Zero
                // or less means the sim has not reached it yet, i.e. it is on time.
                long target = simTickOfNow - age;
                int late = (int)Math.Max(0, (long)simNow - target);
                if (late > ad.MaxStaleTicks)
                    ad.MaxStaleTicks = late; // DIAG (temporary): for the REWIND line

                // Lateness histogram (for Bots:RewindLanes tuning): fixed StatsBucketTicks-wide slices from 0,
                // last bucket = overflow (later than the horizon). Fixed slices show the true distribution
                // SHAPE, so an op can place lanes on the data; the report turns it into a cumulative % (CDF),
                // which answers "a lane at N ticks would catch X% of packets". Reset by ReportStaleHistogram.
                int bucket = late / (int)ad.StatsBucketTicks;
                if (bucket >= ad.StaleBuckets.Length)
                    bucket = ad.StaleBuckets.Length - 1; // overflow (beyond the horizon)
                ad.StaleBuckets[bucket]++;

                if (target < oldestTick)
                    target = oldestTick; // older than the deepest lane — best-effort rewind to the horizon
                uint tick = (uint)target;

                // A packet still queued from before the player went to spectator or left. Its ship is gone from the
                // sim (DrainShipChanges / DrainDepartures), and this must not bring it back.
                Player player = input.Player;
                if (player.Ship == ShipType.Spec || player.Arena != arena)
                    continue;

                int externalId = player.Id;

                // A player the bots may not see (one in a match, where public play is kept apart) is not in their sim
                // either: they would hunt a ship that cannot see them, and its shots would kill them.
                if (IsHiddenFromBots(ad, advisors, player, in input.Packet))
                {
                    RemoveHiddenShip(ad, world, externalId, tick);
                    continue;
                }

                int slot = world.GetOrAllocateShipSlot(new ID(externalId));
                if (slot <= 0)
                {
                    // Every ship slot in the sim is taken; this player is not simulated (bots cannot see or hit them).
                    if (!ad.WarnedShipsFull)
                    {
                        ad.WarnedShipsFull = true;
                        _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena,
                            $"The bot sim has no ship slot left for {player.Name}; bots will not see that player.");
                    }
                    continue;
                }

                if (ad.AddedShipIds.Add(externalId))
                {
                    world.EnqueueCommand(PhysicsAdapter.ShipAddCommand(slot, tick, externalId, input.Ship, input.Freq, in input.Packet));
                    ad.PlayerById[externalId] = player;
                    ad.RealPlayers[externalId] = new RealPlayerState { Ship = input.Ship, Freq = input.Freq, LastToggles = -1, LastBounty = -1 };
                }

                // Where the player's client says its ship is.
                world.EnqueueCommand(PhysicsAdapter.ShipPositionCommand(slot, tick, in input.Packet));

                // And what it says its energy is. The sim's own figure is no use: it does not charge a real player for its
                // shots. The watch gives it to the player's own team and to bots that are meant to know; a learned bot that
                // is meant to know is told.
                ad.Watch?.TellEnergy(slot, input.Packet.Energy * 1000, tick);
                foreach (Bot bot in ad.Bots)
                    if (bot.Brain is LearnedBrain { SeesEnergy: true } learned)
                        learned.TellEnergy(new ID(externalId), input.Packet.Energy * 1000, tick);

                // The toggles and bounty the packet reports, which the sim takes as given for another player's ship
                // (its own simulation of them would drift: they change on the player's own client). Only when they
                // change, to keep the command count down. Bit 7 (idle) is not one the sim reads.
                if (ad.RealPlayers.TryGetValue(externalId, out RealPlayerState state))
                {
                    byte toggles = (byte)((byte)input.Packet.Status & 0x7F);
                    short bounty = unchecked((short)input.Packet.Bounty);
                    if (toggles != state.LastToggles)
                    {
                        world.EnqueueCommand(PhysicsAdapter.ShipToggleRelayCommand(slot, tick, toggles));
                        state.LastToggles = toggles;
                    }
                    if (bounty != state.LastBounty)
                    {
                        world.EnqueueCommand(PhysicsAdapter.ShipBountyRelayCommand(slot, tick, bounty));
                        state.LastBounty = bounty;
                    }
                    ad.RealPlayers[externalId] = state;
                }

                // Their shot, exactly as the packet describes it, so the engine can resolve hits on bots (physics
                // owns damage). The player's own client already ran the fire key's checks.
                if (input.Packet.Weapon.Type != WeaponCodes.Null)
                    world.EnqueueCommand(PhysicsAdapter.RemoteWeaponFireCommand(slot, tick, in input.Packet));
            }
        }

        // Whether the arena keeps a real player's positions from the bots. All bots stand outside any match, so one
        // answers for all.
        private bool IsHiddenFromBots(ArenaData ad, ImmutableArray<IPlayerPositionAdvisor> advisors, Player player, ref readonly C2S_PositionPacket position)
        {
            if (advisors.IsDefaultOrEmpty || ad.Bots.Count == 0)
                return false;

            _playerData.Lock(); // as the advisors are promised
            try
            {
                return IsHiddenFrom(advisors, player, ad.Bots[0].Player, position);
            }
            finally
            {
                _playerData.Unlock();
            }
        }

        // Takes the ship of a player the bots may no longer see out of the sim, if it has one. The slot is kept for the
        // player's return, as for one gone to spectator mode; it is let go when the player leaves (DrainDepartures).
        private static void RemoveHiddenShip(ArenaData ad, ReplayController world, int id, uint tick)
        {
            if (!ad.AddedShipIds.Remove(id))
                return;

            int slot = world.TryGetShipSlot(new ID(id));
            if (slot > 0)
                world.EnqueueCommand(PhysicsAdapter.ShipRemoveCommand(slot, tick, byServer: true));
            ad.RealPlayers.Remove(id);
        }

        // Applies the ship and freq changes the server made since the last pump (Callback_ShipFreqChange), as the
        // server's 0x0D / 0x1D packet is applied by Continuum's clients. Each is stamped at the sim tick of the
        // moment it was made — like a real player's packets — so it lands in the right place among them. A ship the
        // sim does not have yet needs nothing: it is added, as what it is now, when it first reports a position.
        // Runs on the arena thread (inside the pump).
        private void DrainShipChanges(ArenaData ad, Arena arena, ReplayController world, ServerTick now)
        {
            while (ad.ShipChanges.TryDequeue(out ShipChange change))
            {
                Player player = change.Player;
                int id = player.Id;
                uint tick = SimTickOf(ad, world, now, change.Time);

                Bot? bot = FindBot(ad, id);
                if (bot is not null)
                {
                    // The sim is this bot's client, so it gets the full treatment a client gives its own ship (reset,
                    // warp, energy). A change it already has — the ship and freq it was spawned with — is no change.
                    if (change.Ship == bot.SimShip && change.Freq == bot.SimFreq)
                        continue;

                    if (change.Ship == ShipType.Spec)
                    {
                        // Nothing drives a bot in spectator mode; it goes, as if ?killbots had picked it.
                        _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, $"Bot {player.Name} was put in spectator mode; removing it.");
                        RemoveBot(ad, bot, endFake: true);
                        continue;
                    }

                    world.EnqueueCommand(PhysicsAdapter.ShipFrequencyChangeCommand(bot.ShipSlot, tick, change.Freq, otherPlayer: false, toSpectator: false));
                    if (change.Ship != bot.SimShip)
                        world.EnqueueCommand(PhysicsAdapter.ShipTypeChangeCommand(bot.ShipSlot, tick, change.Ship, otherPlayer: false));
                    bot.SimShip = change.Ship;
                    bot.SimFreq = change.Freq;
                    continue;
                }

                if (!ad.RealPlayers.TryGetValue(id, out RealPlayerState state))
                    continue; // not in the sim: it gets the current ship and freq when it is added

                if (change.Ship == state.Ship && change.Freq == state.Freq)
                    continue;

                int slot = world.TryGetShipSlot(new ID(id));
                if (slot <= 0)
                    continue;

                if (change.Ship == ShipType.Spec)
                {
                    // To spectator: the frequency change with the spectator ship, then the ship leaves the sim. The
                    // slot is kept for the player's return — its next ship is added again when it reports a position.
                    world.EnqueueCommand(PhysicsAdapter.ShipFrequencyChangeCommand(slot, tick, change.Freq, otherPlayer: true, toSpectator: true));
                    world.EnqueueCommand(PhysicsAdapter.ShipRemoveCommand(slot, tick, byServer: true));
                    ad.AddedShipIds.Remove(id);
                    ad.RealPlayers.Remove(id);
                    continue;
                }

                // A ship change is always both halves (the server's 0x1D carries the freq too), freq first; a freq
                // change alone is the first half. The sim leaves the rest to the player's own client, whose next
                // position packet says where its ship went.
                world.EnqueueCommand(PhysicsAdapter.ShipFrequencyChangeCommand(slot, tick, change.Freq, otherPlayer: true, toSpectator: false));
                if (change.Ship != state.Ship)
                    world.EnqueueCommand(PhysicsAdapter.ShipTypeChangeCommand(slot, tick, change.Ship, otherPlayer: true));

                state.Ship = change.Ship;
                state.Freq = change.Freq;
                ad.RealPlayers[id] = state;
            }
        }

        // Takes the ships of players who left the arena out of the sim. Runs on the arena thread (inside the pump).
        private void DrainDepartures(ArenaData ad, ReplayController world, ServerTick now)
        {
            while (ad.Departures.TryDequeue(out Departure departure))
            {
                int id = departure.Player.Id;

                Bot? bot = FindBot(ad, id);
                if (bot is not null)
                {
                    // A bot that left by some other way than the module removing it (a staff kick, say).
                    RemoveBot(ad, bot, endFake: false);
                    continue;
                }

                // A spectator, or a player hidden from the bots, has no ship in the sim, but the slot it last had is still
                // kept for it.
                bool hasShip = ad.AddedShipIds.Remove(id);
                int slot = world.TryGetShipSlot(new ID(id));
                if (slot > 0)
                {
                    if (hasShip)
                        world.EnqueueCommand(PhysicsAdapter.ShipRemoveCommand(slot, SimTickOf(ad, world, now, departure.Time), byServer: true));
                    world.ReleaseShipSlot(new ID(id)); // held for one more horizon, for its late packets
                }
                ad.RealPlayers.Remove(id);
                ad.PlayerById.Remove(id);
            }
        }

        // Gives the sim the server's ruling on each death a real player's client reported (Callback_Kill), at the
        // sim tick the ruling was made. Runs on the arena thread (inside the pump).
        private void DrainKillVerdicts(ArenaData ad, ReplayController world, ServerTick now)
        {
            while (ad.KillVerdicts.TryDequeue(out KillVerdict verdict))
            {
                // A player with no ship in the sim is named as no player at all, so that side of the ruling is
                // skipped (an unknown id would otherwise be looked up as slot 0).
                world.PlayerDeath(SimShipId(world, verdict.KilledId), SimShipId(world, verdict.KillerId), verdict.Points,
                    verdict.FlagCount, verdict.Green, SimTickOf(ad, world, now, verdict.Time));
            }
        }

        // The sim's ID for a player, or ID.InvalidID when the sim holds no ship for it.
        private static ID SimShipId(ReplayController world, int playerId)
        {
            ID id = new(playerId);
            return world.TryGetShipSlot(id) > 0 ? id : ID.InvalidID;
        }

        // Tells the sim how many players are in the arena — everyone, spectators and bots included — whenever that
        // changes. Continuum sizes the periodic greens and the random warp area from that count, and the sim holds
        // ships for players in ships only. Runs on the arena thread (inside the pump).
        private void SyncArenaPlayerCount(ArenaData ad, Arena arena, ReplayController world)
        {
            if (Interlocked.Exchange(ref ad.RosterChanged, 0) == 0)
                return;

            int count = 0;
            _playerData.Lock();
            try
            {
                foreach (Player player in _playerData.Players)
                {
                    if (player.Arena == arena && player.Status == PlayerState.Playing)
                        count++;
                }
            }
            finally
            {
                _playerData.Unlock();
            }

            if (count == ad.SentPlayerCount)
                return;

            if (world.SetArenaPlayerCount(count, world.CurrentTick + 1))
                ad.SentPlayerCount = count;
            else
                Volatile.Write(ref ad.RosterChanged, 1); // refused (command buffer full): try again next pump
        }

        // Hands the sim the arena's settings again when they have changed since it was given them (a mid-game
        // settings change: clients are sent the new settings, and the sim switches with them at the same moment).
        // Runs on the arena thread, once a second.
        private void SyncSettings(ArenaData ad, Arena arena, ReplayController world)
        {
            byte[]? applied = ad.AppliedSettings;
            if (applied is null)
                return;

            Span<byte> current = stackalloc byte[applied.Length];
            if (_clientSettings.GetClientSettingsData(arena, current) != applied.Length
                || current.SequenceEqual(applied))
            {
                return;
            }

            // An arena that does not send players the changed settings leaves them on the old ones; so does the sim.
            if (!_configManager.GetBool(arena.Cfg!, "Misc", "SendUpdatedSettings", true))
                return;

            GameSettings settings;
            try
            {
                settings = new GameSettings(current);
            }
            catch (ArgumentException ex)
            {
                _logManager.LogA(LogLevel.Error, nameof(BotsModule), arena, $"Could not read the arena's changed settings for the bot sim ({ex.Message}).");
                current.CopyTo(applied); // do not retry the same bytes every second
                return;
            }

            if (world.ChangeSettings(in settings, world.CurrentTick + 1))
            {
                current.CopyTo(applied);
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, "The arena's settings changed; the bot sim now uses the new ones.");
            }
        }

        // The sim tick that the wall-clock moment `when` corresponds to — the same mapping as real players'
        // packets (see DrainPositionInputs): `now` is sim tick CurrentTick + TickDebt. Never older than the
        // deepest rollback lane can still take, and never in the past for a moment that has not been simulated yet.
        private static uint SimTickOf(ArenaData ad, ReplayController world, ServerTick now, ServerTick when)
        {
            int age = Math.Max(0, now - when);
            long tick = (long)world.CurrentTick + ad.TickDebt - age;
            long oldestTick = (long)world.CurrentTick - world.MaxDelay + 1;
            return (uint)Math.Max(tick, Math.Max(oldestTick, 1));
        }

        // Physics is authoritative for weapons/damage: translate its events into server actions. The sim plays
        // every ship as its own client would, so for a bot its events include the requests and reports that
        // client would send the server — a death (PlayerDied), a ball catch (BallPickedUp) or throw (BallFired),
        // a flag drop (FlagDropRequested), a goal — which are made here on the bot's behalf. The same events for a
        // real player are ignored: that player's own client sends them. (A bot's shots are picked up tick by tick
        // in CaptureBotFires.)
        private void ProcessEvents(ArenaData ad, Arena arena, ReplayController world)
        {
            PhysicsEventCollector? collector = ad.EventCollector;
            if (collector is null)
                return;

            ad.GoalsThisTick.Clear();

            foreach (EventSink.Entry e in collector.Events)
            {
                switch (e.Kind)
                {
                    case EventKind.PlayerDied:
                        // The dying client's death report (IntC = the bounty it died with). Delivered once per death,
                        // including one a rollback turned up after the fact.
                        // DIAG (temporary): BOTCOMBAT kills and deaths, as the sim saw them (a real player's own
                        // client has the last word on its death).
                        if (e.SecondaryId.Int != e.PrimaryId.Int && FindBot(ad, e.SecondaryId.Int) is not null)
                            ad.Combat.Kills++;
                        if (FindBot(ad, e.PrimaryId.Int) is not null)
                            ad.Combat.Deaths++;
                        HandleDeath(ad, arena, e.PrimaryId.Int, e.SecondaryId.Int, (short)e.IntC);
                        break;

                    case EventKind.WarpFlash:
                        // The sim put a ship somewhere else in one step: a door closed on it (or a brick was
                        // laid on it) and it was thrown to a random spot, or it respawned, or took a wormhole, or
                        // the server warped it. For a bot, the route it was following starts from where it no
                        // longer is — drop it, so the next Think plans from where it is. (Its next position packet
                        // carries the flash bit, from the sim's FlashTick — see SendBot.)
                        FindBot(ad, e.PrimaryId.Int)?.Nav.Invalidate();
                        break;

                    case EventKind.PrizePickedUp:
                        // A bot took a green: its client would tell the server (a player's own client does).
                        if (FindBot(ad, e.SecondaryId.Int) is Bot picker)
                        {
                            ReportBotGreen(picker, in e);
                            ad.Combat.Greens++; // DIAG (temporary): BOTCOMBAT
                        }
                        break;

                    case EventKind.BrickDropRequested:
                        // A bot's brick key went through: the server lays the brick, as for a player's request.
                        if (FindBot(ad, e.PrimaryId.Int) is Bot bricklayer)
                        {
                            LayBotBrick(arena, bricklayer, e.IntA, e.IntB);
                            ad.Combat.Bricks++; // DIAG (temporary): BOTCOMBAT
                        }
                        break;

                    case EventKind.PortalPlaced:
                        if (FindBot(ad, e.PrimaryId.Int) is not null)
                            ad.Combat.Portals++; // DIAG (temporary): BOTCOMBAT
                        break;

                    // (EventKind.BallPickedUp is deliberately not handled: the sim has only the nearest ship ask for a loose ball,
                    // so the bots ask for themselves, in AskForBall.)

                    case EventKind.BallFired:
                        // A bot threw the ball (its kick, or its carry timer running out): tell the server, with the
                        // throw exactly as the sim made it — the event is the whole throw packet.
                        if (ad.Balls is not null && e.PrimaryId.Int == SimBallExternalId
                            && FindBot(ad, e.SecondaryId.Int) is Bot thrower)
                        {
                            thrower.CarryEndsTick = 0;
                            ServerTick simNow = ServerTick.Now - (uint)Math.Max(0, ad.TickDebt);
                            uint age = world.CurrentTick > e.Tick ? world.CurrentTick - e.Tick : 0u;
                            if (!ad.Balls.TryShootBall(arena, 0, thrower.Player, (short)e.IntA, (short)e.IntB,
                                    (short)(e.IntD & 0xFFFF), (short)(e.IntD >> 16), simNow - age))
                            {
                                // Refused: the server's ball is unchanged, but the sim's is loose. Give the sim the
                                // server's record again.
                                ad.LastBallRecord = default;
                            }
                        }
                        break;

                    case EventKind.DamageTaken:
                        // What a client puts in its watch-damage report. A bot has no client, so this reports for it.
                        if (FindBot(ad, e.PrimaryId.Int) is Bot damaged)
                            ReportDamage(ad, damaged, world, in e);
                        break;

                    case EventKind.FlagDropRequested:
                        // A bot's client would ask the server to drop its flags (carry timer ran out, hit in a safe
                        // zone, ship reset). The sim keeps them until the server rules; the drop then reaches the sim
                        // as the bot's new flag count (Callback_FlagLost → DrainFlagChanges).
                        if (ad.CarryFlags is not null && FindBot(ad, e.PrimaryId.Int) is Bot dropper)
                            ad.CarryFlags.TryDropFlags(dropper.Player);
                        break;

                    case EventKind.GoalScored:
                        // One goal per (ball, scorer) per heartbeat. The ball sits on the goal tile and
                        // re-emits GoalScored on every remaining sub-tick until ReconcileBallToSim removes it,
                        // which would otherwise credit the same goal ~PumpTicks times. Keyed by ball id so an
                        // arena with multiple balls still scores each independently.
                        long goalKey = ((long)e.PrimaryId.Int << 32) | (uint)e.SecondaryId.Int;
                        if (ad.GoalsThisTick.Add(goalKey))
                            HandleGoalScored(ad, arena, world, in e);
                        break;

                    case EventKind.WeaponHit:
                        // DIAG (temporary): a weapon damaged a ship. PrimaryId=victim, SecondaryId=firer,
                        // IntA=WeaponTypes, IntB=damage in 1/1000 energy. The sim now emits this for BOMB-BLAST
                        // victims too (not just bullets), so a prox bomb that actually hurts a ship in our
                        // authoritative sim shows up here — if the bomb "eats" visually but no HIT line names
                        // the nearby ship, our blast didn't include it.
                        if (ad.Diagnostics)
                            _logManager.LogM(LogLevel.Info, nameof(BotsModule),
                                $"HIT victim={e.PrimaryId.Int} firer={e.SecondaryId.Int} wpn={(WeaponTypes)e.IntA} dmg1000={e.IntB}");
                        // A learned bot watches every hit, as a player sees every explosion: that is how it judges its
                        // enemy's energy, which it is never told.
                        foreach (Bot watcher in ad.Bots)
                            if (watcher.Brain is IWatchesHits learned)
                                learned.Hurt(new ID(watcher.Player.Id), e.PrimaryId, e.IntB, e.Tick);

                        // DIAG (temporary): BOTCOMBAT hits — damage a bot's weapon did (a bomb counts once per ship
                        // its blast reaches).
                        if (FindBot(ad, e.SecondaryId.Int) is Bot hitter)
                        {
                            if ((WeaponTypes)e.IntA is WeaponTypes.Bullet or WeaponTypes.BouncingBullet)
                                ad.Combat.BulletHits++;
                            else if ((WeaponTypes)e.IntA is WeaponTypes.Bomb or WeaponTypes.ProximityBomb or WeaponTypes.Thor)
                                ad.Combat.BombHits++;

                            // The brain's record of its shots: a hit by its own gun or bomb shot on another ship.
                            // IntC is the word the hit carried: 7 for a burst pellet, 0xF for shrapnel — neither is a
                            // shot the bot aimed.
                            if (hitter.Brain is ITickControlledBrain recorded && e.IntC != 7 && e.IntC != 0x0F
                                && e.PrimaryId.Int != e.SecondaryId.Int)
                                recorded.Hits.Hit((WeaponTypes)e.IntA);
                        }
                        break;

                    case EventKind.BombExploded:
                        // DIAG (temporary): a bomb detonated. NOTE the payload differs from WeaponHit —
                        // PrimaryId=firer, SecondaryId=bombId, IntA=weaponLevel, IntB=shrapCount. This only
                        // marks THAT a detonation happened and by whom; per-victim damage comes through the
                        // WeaponHit events above.
                        if (ad.Diagnostics)
                            _logManager.LogM(LogLevel.Info, nameof(BotsModule),
                                $"BOMB detonated firer={e.PrimaryId.Int} bomb={e.SecondaryId.Int} level={e.IntA} shrap={e.IntB}");
                        break;

                    // (EventKind.BrickPlaced is deliberately not handled: bricks reach the nav overlay from
                    // DrainBrickInputs, with their full extent and real expiry, at the moment the server's brick
                    // module reports them — which also covers bricks that land inside a rollback rebuild.)

                    case EventKind.CanonicalRebuilt:
                        // DIAG (temporary): a late real-player command rewound the snapshot lanes (the rollback
                        // firing). Just COUNT them here — the honest rewind depth is the packet staleness tracked
                        // in DrainPositionInputs (MaxStaleTicks), NOT currentTick - fromTick, which overcounts by
                        // ~PumpTicks because currentTick has already advanced a full pump past the drain.
                        ad.RebuildCount++;
                        break;

                    case EventKind.WeaponAdded:
                    case EventKind.WeaponRemoved:
                    case EventKind.WeaponAdjusted:
                        // DIAG (temporary): what a rollback did to a weapon that was in flight. Counted for the
                        // REWIND line, split by whether a bot or a real player fired it (PrimaryId = the firer).
                        bool botFired = FindBot(ad, e.PrimaryId.Int) is not null;
                        int kindIndex = e.Kind == EventKind.WeaponAdded ? 0 : e.Kind == EventKind.WeaponRemoved ? 1 : 2;
                        ad.WeaponCorrections[kindIndex + (botFired ? 3 : 0)]++;
                        break;

                    case EventKind.PendingCommandsOverflow:
                        // The sim refused a command — its command buffer is full (Bots:MaxCommandsPerTick).
                        // Counted here, reported once a second by the pump's health check.
                        ad.RefusedCommands++;
                        break;

                    case EventKind.LanesRetuned:
                        // The controller re-seated its intermediate lanes to fit the lag it has been seeing
                        // (IntA = rebuilds it judged by). Keep our copy current — the staleness report prints
                        // it — and tell the op where the lanes went.
                        string lanesBefore = string.Join(",", ad.Lanes);
                        if (ad.Lanes.Length == world.SnapshotCount)
                            world.CopyLaneDelays(ad.Lanes);
                        _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                            $"Rollback lanes re-seated to [{string.Join(",", ad.Lanes)}] ticks (were [{lanesBefore}]), from {e.IntA} rewinds observed.");
                        break;

                    case EventKind.SaveSpacingRetuned:
                        // Saves mode: the controller moved its switch point between dense and sparse saves to fit the
                        // lag it has been seeing (IntA = rewinds it judged by, IntB = old, IntC = new, in ticks).
                        _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                            $"Rollback save switch point moved to {e.IntC} ticks (was {e.IntB}): saves {SaveShape(world)} " +
                            $"({world.SaveCount} saves), from {e.IntA} rewinds observed.");
                        break;
                }
            }

            collector.Clear();
        }

        // Tells whoever is watching a bot's damage (?watchdamage, or a module keeping statistics) of one hit on it. The watch
        // module's lists belong to the mainloop; here, on the arena thread, only their counts are looked at, to save the trip when
        // nobody is watching.
        private void ReportDamage(ArenaData ad, Bot bot, ReplayController world, in EventSink.Entry e)
        {
            if (ad.WatchDamage is not IWatchDamage watch || !watch.TryGetWatchCount(bot.Player, out int players, out int callbacks) || players + callbacks <= 0)
                return;

            // The bot itself, for damage that is nobody's doing (a wormhole), and when the attacker has gone.
            Player attacker = ad.PlayerById.TryGetValue(e.SecondaryId.Int, out Player? known) ? known : bot.Player;
            uint age = world.CurrentTick > e.Tick ? world.CurrentTick - e.Tick : 0u;
            DamageData damage = new(
                attacker.ArenaSlot,
                PhysicsAdapter.ToWeaponData((ushort)(e.IntA & 0xFFFF)),
                energy: (short)(e.IntA >> 16),
                damage: (short)(e.IntB / 1000),
                timestampOffset: 0);
            _mainloop.QueueMainWorkItem(
                static work => work.Watch.FakeDamage(work.Bot, work.When, [work.Damage]),
                (Watch: watch, Bot: bot.Player, When: ServerTick.Now - (uint)Math.Max(0, ad.TickDebt) - age, Damage: damage));
        }

        private static Bot? FindBot(ArenaData ad, int playerId)
        {
            foreach (Bot b in ad.Bots)
                if (b.Player.Id == playerId)
                    return b;
            return null;
        }

        // victimId died with `bounty`; attackerId is the killer the engine stamped on PlayerDied (== victimId for a
        // suicide/environmental death, or an unresolved id that just falls through to self-attribution).
        // For a bot, this is its client's death report: the server rules on it as on any player's (IGame.FakeDeath —
        // advisors, points, green, flag transfer, the kill packet, KillCallback), and Callback_Kill hands that ruling
        // to the sim (PlayerDeath), which applies the outcome — the sim only exploded the ship.
        private void HandleDeath(ArenaData ad, Arena arena, int victimId, int attackerId, short bounty)
        {
            if (!ad.PlayerById.TryGetValue(victimId, out Player? victim))
                return;

            // Only DRIVE deaths for bots. A real client is authoritative over its own death (it dies from
            // its own client-side damage model); killing a real player from the sim would kill them
            // out from under their client. See the PvP-vs-humans TODO below.
            if (victim.Type != ClientType.Fake)
                return;

            // The killer, if it is still playing here; otherwise (environmental, unattributed, or it has since left) the
            // death is the bot's own, as a client reports one nobody caused.
            Player? killer = null;
            if (attackerId != victimId
                && ad.PlayerById.TryGetValue(attackerId, out Player? attacker)
                && attacker.Status == PlayerState.Playing
                && attacker.Arena == arena)
                killer = attacker;

            // DIAG (temporary): confirm attribution.
            if (ad.Diagnostics)
                _logManager.LogM(LogLevel.Info, nameof(BotsModule),
                    $"DEATH {victim.Name} killed by {(killer?.Name ?? "<self/env>")} bounty={bounty}");

            _game.FakeDeath(victim, killer ?? victim, bounty);

            // A turret that died has taken all its damage: it is destroyed for good. Tell the game types, and leave it
            // to explode; UpdateTurrets removes it once the explosion has played.
            if (FindBot(ad, victimId) is { Turret: TurretState turret } && !turret.Destroyed)
            {
                turret.Destroyed = true;
                turret.DamageLeft = 0;
                BotTurretDestroyedCallback.Fire(arena, arena, victim, killer);
            }

            // TODO(respawn): re-add the bot's ship to the sim at a spawn point after its death delay.
            // TODO(real players): a real client is normally authoritative over its own death. Driving
            // a real player's death purely from the server needs energy + death sync to feel right;
            // decide the policy (server-authoritative combat vs. advisory) before enabling PvP damage
            // against humans.
        }

        // Builds a bot's Mode-3 ball view. POSSESSION comes from the SERVER's authoritative ball (bd.Carrier),
        // so a bot's decisions never lag the sim's optimistic prediction. A loose ball's POSITION comes from the
        // sim (its flight, which matches the client's dead-reckoning); a carried ball sits on its carrier.
        // Positions are Coordinates1000, matching sim ship state.
        private static BallView BuildBallView(Bot bot, ReplayController world, int simSlot, in BallData server)
        {
            WorldState w = world.Canonical;
            ref readonly ShipState s = ref w.Ships[bot.ShipSlot];
            ushort myFreq = s.Frequency;

            BallPossession owner;
            int carrierId = 0;
            ushort carrierFreq = 0;
            int holdTicksLeft = 0;
            Point ballPos;
            Point ballVel = default;

            if (server.State == BallState.Carried && server.Carrier is not null)
            {
                carrierId = server.Carrier.Id;
                carrierFreq = (ushort)server.Freq;
                owner = server.Carrier == bot.Player ? BallPossession.Mine
                      : carrierFreq == myFreq ? BallPossession.Teammate
                      : BallPossession.Enemy;
                ballPos = new Point(server.X * 1000, server.Y * 1000);

                // Carry timer is a sim-side game-rule prediction — read it only when the sim agrees we hold it.
                if (owner == BallPossession.Mine
                    && simSlot >= 0 && (uint)simSlot < (uint)w.MaxBalls && w.BallSlotInUse[simSlot]
                    && w.TryGetBallCarrierSlot(simSlot, out int cs) && cs == bot.ShipSlot)
                {
                    holdTicksLeft = w.Ships[bot.ShipSlot].BallCarryTimeLeft;
                }
            }
            else if (server.State == BallState.OnMap)
            {
                owner = BallPossession.Loose;

                // Loose position/velocity from the sim's flight; fall back to the server's fire event if the
                // sim ball isn't tracked/loose yet (e.g. the tick it was just seeded).
                if (simSlot >= 0 && (uint)simSlot < (uint)w.MaxBalls && w.BallSlotInUse[simSlot]
                    && !w.TryGetBallCarrierSlot(simSlot, out _))
                {
                    ref readonly SimBall ball = ref w.Balls[simSlot];
                    ballPos = ball.Coordinates1000;
                    ballVel = ball.Velocity;
                }
                else
                {
                    ballPos = new Point(server.X * 1000, server.Y * 1000);
                    ballVel = new Point(server.XSpeed, server.YSpeed);
                }
            }
            else
            {
                return default; // not in play
            }

            // Offence: nearest goal THIS bot can score in.
            bool hasGoal = world.TryGetNearestGoal(s.Coordinates1000, myFreq, out Point goal);

            // Defence: when an enemy carries, the goal THAT enemy scores in — the one we guard.
            bool hasDefend = false;
            Point defendGoal = default;
            if (owner == BallPossession.Enemy)
                hasDefend = world.TryGetNearestGoal(ballPos, carrierFreq, out defendGoal);

            // Last toucher = the ball's current/most-recent carrier (server.Carrier persists on a loose ball as
            // its last shooter), so a bot can tell "this is my own live shot, don't chase it yet".
            int lastToucherId = server.Carrier?.Id ?? 0;

            return new BallView(true, owner, ballPos, ballVel, carrierId, hasGoal, goal, hasDefend, defendGoal, holdTicksLeft, lastToucherId);
        }

        // Gives the sim the server's ball record whenever it changes — the record Continuum's clients get in the
        // server's ball packet: who holds the ball, or where and how it was last thrown and when. The sim treats
        // it as clients do: a held record is the only thing that makes a ship carry the ball (its own catch is
        // only a request), and a loose one is flown on from the throw to where the ball is now. Between changes
        // the sim flies the ball itself, so an unchanged record is not given again.
        private void ReconcileBallToSim(ArenaData ad, Arena arena, ReplayController world)
        {
            if (ad.Balls is null || !ad.Balls.TryGetBallData(arena, 0, out BallData server))
                return;

            WorldState w = world.Canonical;
            int slot = world.GetOrAllocateBallSlot(new ID(SimBallExternalId));
            if (slot <= 0)
                return; // every ball slot in the sim is taken
            ad.SimBallSlot = slot;
            uint applyTick = world.CurrentTick + 1;
            bool simActive = (uint)slot < (uint)w.MaxBalls && w.BallSlotInUse[slot];

            if (server.State is not (BallState.Carried or BallState.OnMap))
            {
                // Waiting / None — not in play. Drop the sim ball if it lingers (e.g. after a goal).
                if (simActive)
                    world.EnqueueCommand(PhysicsAdapter.BallRemoveCommand(slot, applyTick));
                ad.LastBallRecord = default;
                return;
            }

            BallRecord record = new(server.State, server.Carrier?.Id ?? -1, server.X, server.Y, server.XSpeed, server.YSpeed, server.Time);
            if (simActive && record == ad.LastBallRecord)
                return;

            ID holder = server.Carrier is not null ? new ID(server.Carrier.Id) : ID.InvalidID;
            Point position = new(server.X * 1000, server.Y * 1000);
            bool fed;
            if (server.State == BallState.Carried)
            {
                // Held: the record names the carrier (none = a ball the server holds back, which stays frozen).
                fed = world.SyncBallState(new ID(SimBallExternalId), held: true, holder,
                    position, default, (ushort)server.Freq, 0, applyTick);
            }
            else
            {
                // Loose: the throw (origin, velocity, the moment of the throw — on the sim's clock, as for real
                // players' packets) and the last thrower. The sim flies it on from the throw to now.
                long fireTick = (long)world.CurrentTick + ad.TickDebt - Math.Max(0, ServerTick.Now - server.Time);
                fed = world.SyncBallState(new ID(SimBallExternalId), held: false, holder,
                    position, new Point(server.XSpeed, server.YSpeed), (ushort)server.Freq,
                    (int)((long)applyTick - fireTick), applyTick, recordTimestamp: fireTick > 0 ? (uint)fireTick : 0u);
            }

            if (fed)
                ad.LastBallRecord = record;
        }

        // A bot is lining up a throw (Bot.KickPending). The sim throws the ball along the ship's facing, at the
        // ship's velocity plus Soccer:BallSpeed, so the bot has to face the direction that sends the ball at its
        // target — allowing for its own drift — and throw once it does. Returns the facing to steer toward this
        // tick; enqueues the throw when the ship already faces it (or has tried for long enough). Gives up when
        // the bot no longer carries the ball.
        private byte TryBotKick(ArenaData ad, ReplayController world, Bot bot, uint cmdTick, byte steerRotation)
        {
            WorldState w = world.Canonical;
            if (ad.SimBallSlot <= 0 || (uint)ad.SimBallSlot >= (uint)w.MaxBalls || !w.BallSlotInUse[ad.SimBallSlot]
                || !w.TryGetBallCarrierSlot(ad.SimBallSlot, out int carrierSlot) || carrierSlot != bot.ShipSlot)
            {
                bot.KickPending = false; // only the carrier can throw
                return steerRotation;
            }

            ref readonly ShipState s = ref w.Ships[bot.ShipSlot];
            byte kickRotation = KickRotation(in s, bot.KickTarget);

            // The throw goes along the facing the ship has after this tick's turn. Steering holds no turn key once
            // the ship faces kickRotation, so a ship already there throws along it.
            if (s.Rotation == kickRotation || (int)(cmdTick - bot.KickDeadline) >= 0)
            {
                world.EnqueueCommand(PhysicsAdapter.BallFireCommand(bot.ShipSlot, ad.SimBallSlot, cmdTick));
                bot.KickPending = false;
            }

            return kickRotation;
        }

        // The facing that throws the ball at `target`. The throw adds SoccerBallSpeed along the facing to the ship's
        // velocity; to have the resultant (shipVel + kick) point straight at the target, solve |t*u - shipVel| =
        // speed for t > 0 (u = unit vector toward the target) and face along t*u - shipVel. If the ship is moving
        // too fast to fully compensate, just face the target and accept some skew. The facing is one of the 40
        // ship rotations, so the aim is to the nearest of those.
        private static byte KickRotation(in ShipState s, Point target)
        {
            double dx = target.X - s.Coordinates1000.X;
            double dy = target.Y - s.Coordinates1000.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0)
                return s.Rotation;

            double speed = s.ShipSettings.SoccerBallSpeed;
            double vx = s.Velocity.X, vy = s.Velocity.Y;
            double ux = dx / len, uy = dy / len;
            double dDotV = ux * vx + uy * vy;
            double disc = dDotV * dDotV - (vx * vx + vy * vy) + speed * speed;
            double t = disc >= 0 ? dDotV + Math.Sqrt(disc) : -1;

            double kx = t > 0 ? ux * t - vx : ux;
            double ky = t > 0 ? uy * t - vy : uy;
            double klen = Math.Sqrt(kx * kx + ky * ky);
            if (klen <= 0)
                return s.Rotation;

            // DirectionToRotation takes integer components; scale the unit vector up so rounding does not matter.
            return WorldState.DirectionToRotation((int)Math.Round(kx / klen * 1_000_000), (int)Math.Round(ky / klen * 1_000_000));
        }

        // The sim detected the ball entering a goal. Credit the goal server-side (advisors + scoring callback
        // + respawn) via IBalls.TryReportGoal — but only for BOT scorers; a real player's goal is reported by
        // their own client. Then reset the sim ball so it doesn't sit on the goal re-emitting GoalScored each
        // tick (the library deliberately leaves it there for the host to remove).
        private void HandleGoalScored(ArenaData ad, Arena arena, ReplayController world, in EventSink.Entry e)
        {
            // Payload: SecondaryId = scorer, IntB = goal tile packed as (tileY << 10) | tileX.
            if (ad.Balls is not null
                && ad.PlayerById.TryGetValue(e.SecondaryId.Int, out Player? scorer)
                && scorer.Type == ClientType.Fake)
            {
                TileCoordinates goalTile = new((short)(e.IntB & 1023), (short)(e.IntB >> 10));
                ad.Balls.TryReportGoal(arena, 0, scorer, goalTile);
            }

            // Remove the goal-sitting sim ball so it stops re-emitting GoalScored; ReconcileBallToSim then
            // re-seeds (or clears) from the server's respawned/phasing ball.
            if (ad.SimBallSlot >= 0 && (uint)ad.SimBallSlot < (uint)world.Canonical.MaxBalls
                && world.Canonical.BallSlotInUse[ad.SimBallSlot])
            {
                world.EnqueueCommand(PhysicsAdapter.BallRemoveCommand(ad.SimBallSlot, world.CurrentTick + 1));
            }
        }

        #endregion

        #region Commands

        // Builds the arena's physics world (and nav) on first use. Deferred out of AttachModule so the
        // arena's client settings are loaded by the time we read them; otherwise the sim gets all-zero
        // ship settings and bots spawn frozen. Runs on the ARENA thread (from the spawn work items), which
        // is the single writer of ad.World/Nav/etc., so it needs no locks — the tick cannot run concurrently
        // with it. The settings/map reads it makes are thread-safe (no mainloop assertion).
        private void EnsureWorld(Arena arena, ArenaData ad)
        {
            if (ad.World is not null)
                return;

            ServerTick createdAt = ServerTick.Now;
            ad.World = _worldProvider.CreateWorld(arena, createdAt, ad.Lanes, in ad.Saves, ad.MaxCommandsPerTick);
            if (ad.World is not null)
            {
                // Start the sim clock: the world's tick corresponds to this wall-clock moment, with nothing owed.
                ad.LastPumpTime = createdAt;
                ad.TickDebt = 0;

                ad.EventCollector = new PhysicsEventCollector();
                ad.World.SetEventListener(ad.EventCollector);
                ad.Watch = new FightWatch(ad.World.Canonical.MaxShips);

                // The settings the world was just configured with, so SyncSettings can tell when they change. (Read
                // again rather than passed back: nothing changes them between the two reads on this thread that
                // SyncSettings would not then pick up.)
                byte[] settings = new byte[S2C_ClientSettings.Length];
                if (_clientSettings.GetClientSettingsData(arena, settings) == settings.Length)
                    ad.AppliedSettings = settings;

                // And the arena's head count, at the first pump.
                ad.SentPlayerCount = -1;
                Volatile.Write(ref ad.RosterChanged, 1);

                // DIAG (temporary): have the sim say what each rollback did to the weapons in flight (added /
                // removed / adjusted), so the REWIND line can count it. The server itself has no use for
                // these yet: there is no packet that takes a weapon back or moves one on a client, and a QS
                // client running the same sim raises them for itself. Remove with the rest of the REWIND diag.
                ad.World.EmitWeaponCorrectionEvents = true;

                if (ad.Saves.Interval > 0)
                {
                    // Saves mode: let the controller move its switch point to the lag it observes (unless turned off).
                    bool retuning = ad.AutoTuneSaves && ad.World.EnableSaveSpacingAutoTune(in ad.SaveTune);
                    ad.LastSaveStatsTick = ad.World.CurrentTick;
                    _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                        $"Rollback saves: {SaveShape(ad.World)} over a {ad.World.MaxDelay}-tick horizon ({ad.World.SaveCount} saves); " +
                        (!ad.World.SaveSpacing.IsMixed ? "no switch point."
                            : retuning ? $"switch point re-tuned every {ad.SaveRetuneMinutes} min to cover {ad.SaveCoverage}% of rewinds."
                            : "switch point fixed (no re-tuning)."));
                }
                else
                {
                    // Let the controller re-seat its intermediate lanes from the lag it observes (unless an op
                    // pinned them with Bots:RewindLanes, or turned re-seating off).
                    bool retuning = ad.AutoTuneLanes && ad.World.EnableLaneAutoTune(in ad.LaneTune);
                    _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                        $"Rollback lanes start at [{string.Join(",", ad.Lanes)}] ticks; " +
                        (retuning ? $"re-seated every {ad.LaneRetuneMinutes} min from observed lag." : "fixed (no re-seating)."));
                }
                GridNavigation navGrid = GridNavigation.Build(ad.World.Canonical.Level, ShipRadiusTiles);
                navGrid.MaxSearchExpansions = ad.NavSearchLimit;
                ad.Nav = navGrid;

                // DIAG (temporary): if BlockedTiles is ~0, the nav grid has no walls (map tiles didn't reach
                // it) — which would make bots navigate straight through everything and pin on physical walls.
                NavStats ns = ad.Nav.Stats;
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                    $"NAV built: regions={ns.RegionCount} portals={ns.PortalCount} blockedTiles={ns.BlockedTiles} hasTileData={ad.World.Canonical.Level.HasTileData}");

                // Optional: the arena's carry-flag game and ball game (null if not enabled here). Held for
                // the arena's lifetime and released in DetachModule.
                ad.CarryFlags = arena.GetInterface<ICarryFlagGame>();
                ad.Balls = arena.GetInterface<IBalls>();
                ad.WatchDamage = arena.GetInterface<IWatchDamage>();
            }
        }

        // The bot profile the next token names (easy, medium, hard, or one of the arena's [BotProfile-<name>] sections),
        // taking the token; otherwise the arena's medium, leaving the token. A built-in profile carries the arena's
        // changes to it. `otherwise` is the built-in profile to use instead of medium.
        private BotProfile TakeProfile(Arena arena, ref ReadOnlySpan<char> parms, string otherwise = "medium")
        {
            BotProfile builtIn = BotProfile.FromName(otherwise);
            ConfigHandle? ch = arena.Cfg;
            if (ch is null)
                return builtIn;
            if (BotProfileConfig.TryGet(_configManager, ch, PeekToken(parms), out BotProfile named))
            {
                parms = PopToken(parms);
                return named;
            }
            return BotProfileConfig.TryGet(_configManager, ch, otherwise, out BotProfile configured) ? configured : builtIn;
        }

        // A brain for one learned bot. Seeded apart from every other, so that two bots on one network do not move alike.
        private static ITickControlledBrain NewLearnedBrain(LearnedModels.Model model, BotProfile profile)
            => model.PlaysBall ? new LearnedBallBrain(model.Network, profile, Random.Shared.Next()) : new LearnedBrain(model.Network, profile, Random.Shared.Next());

        // Why a learned bot cannot play here, or null if it can: LearnedModels.WhyNot, and for one that plays ball, that there is a ball game
        // to play, which this then keeps for it.
        private string? WhyNotLearned(ArenaData ad, Arena arena, LearnedModels.Model model, ShipType ship)
            => LearnedModels.WhyNot(model, ad.World!, ship) ?? (model.PlaysBall ? UseBallGame(ad, arena) : null);

        // The ship of a learned ball player that is not told: those the two teams of a ball arena fly.
        private static ShipType BallShip(short freq) => (freq & 1) == 0 ? ShipType.Warbird : ShipType.Javelin;

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "[combat|ball [<profile>] | learned [<model>] [<profile>]] [<ship>] [<freq>] [<name>] | list [all]",
            Description = """
                Spawns a server-side bot at your position (the map centre if you are spectating).
                list: lists the arena's bots instead, as ?listbots does.
                combat: fights the other teams. ball: plays the ball game (gets, carries and scores the ball).
                learned: flown by a trained network, which fights or plays the ball game. model: a file in the zone's
                conf/bots, without its extension; not needed if there is only one. It flies only the ships and settings
                it was trained with; a ball player takes the Warbird on even freqs and the Javelin on odd ones.
                profile: easy, medium (the default), hard or ultra, or one the arena's config defines in a
                [BotProfile-<name>] section. A learned bot takes its reactions and aim from it, and is hard by default;
                an ultra one is also told its enemy's true energy.
                ship: a ship's name or its first letters, at least three (jav, levi); Warbird by default.
                freq: 0 to 9999, default 0; bots attack other freqs. name: the rest of the line, default Bot.
                Examples: ?spawnbot combat hard jav 1 Hard Jav   ?spawnbot learned 1 Rival
                Only works in arenas that attach SS.Bots.BotsModule. Use ?killbots to remove them.
                """)]
        private void Command_spawnbot(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            // ?spawnbot list [all]: the same as ?listbots.
            if (PeekToken(parameters.Trim()).Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                ListBots(player, PopToken(parameters.Trim()));
                return;
            }

            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            // The command is zone-wide, but a bot only runs where the module is attached: anywhere else it would
            // be created and then never move or see anyone.
            if (!ad.Attached)
            {
                _chat.SendMessage(player, "Bots: this arena has no bots. Add SS.Bots.BotsModule to its Modules:AttachModules.");
                return;
            }

            // Usage: ?spawnbot [orbit|straight|combat|ball [<profile>]] [ship] [freq] [name]. Optional brain
            // selector (then a profile for combat/ball: easy, medium, hard, or one the arena's config defines in a
            // [BotProfile-<name>] section — see BotProfileConfig), then an optional ship (default Warbird), then an
            // optional numeric freq (default 0), then the name. "straight" = wall-collision probe; "combat" = Mode 4
            // fighter; "ball" = Mode 3 soccer (retrieve/carry/score/defend). Spawn bots on different freqs to have
            // them play/fight.
            ReadOnlySpan<char> parms = parameters.Trim();

            IBotBrain brain = new OrbitBrain();
            string brainLabel = "orbit";
            BotLabel label = new("orbit", null, null, "?spawnbot");
            LearnedModels.Model? model = null; // for a learned bot: checked against the arena once its world is there
            ReadOnlySpan<char> token = PeekToken(parms);
            if (token.Equals("straight", StringComparison.OrdinalIgnoreCase))
            {
                brain = new StraightBrain();
                brainLabel = "straight";
                label = label with { Kind = "straight" };
                parms = PopToken(parms);
            }
            else if (token.Equals("combat", StringComparison.OrdinalIgnoreCase))
            {
                parms = PopToken(parms);
                BotProfile profile = TakeProfile(arena, ref parms);
                brain = new CombatBrain(profile);
                brainLabel = $"combat/{profile.Name}";
                label = label with { Kind = "combat", Profile = profile.Name };
            }
            else if (token.Equals("ball", StringComparison.OrdinalIgnoreCase))
            {
                parms = PopToken(parms);
                BotProfile profile = TakeProfile(arena, ref parms);
                brain = new BallBrain(profile);
                brainLabel = $"ball/{profile.Name}";
                label = label with { Kind = "ball", Profile = profile.Name };
            }
            else if (token.Equals("learned", StringComparison.OrdinalIgnoreCase))
            {
                parms = PopToken(parms);
                if (!PeekToken(parms).IsEmpty && _models.TryGet(PeekToken(parms), out LearnedModels.Model named))
                {
                    model = named;
                    parms = PopToken(parms);
                }
                else if (_models.TryGet(default, out LearnedModels.Model only))
                    model = only;
                else
                {
                    _chat.SendMessage(player, $"Bots: say which model is to fly it. There are: {_models.Names} (conf/bots).");
                    return;
                }
                BotProfile profile = TakeProfile(arena, ref parms, "hard");
                brain = NewLearnedBrain(model, profile);
                brainLabel = $"learned/{model.Name}/{profile.Name}";
                label = label with { Kind = model.PlaysBall ? "learned ball" : "learned", Model = model.Name, Profile = profile.Name };
            }
            else if (token.Equals("orbit", StringComparison.OrdinalIgnoreCase))
            {
                parms = PopToken(parms);
            }

            // Optional ship as the next token (a ship's name, or its first three letters or more); otherwise Warbird.
            ShipType ship = ShipType.Warbird;
            bool shipGiven = TryParseShip(PeekToken(parms), out ShipType parsedShip);
            if (shipGiven)
            {
                ship = parsedShip;
                parms = PopToken(parms);
            }

            // Optional numeric freq (0-9999) as the next token; otherwise default 0.
            short freq = 0;
            if (short.TryParse(PeekToken(parms), out short parsedFreq) && parsedFreq >= 0 && parsedFreq <= 9999)
            {
                freq = parsedFreq;
                parms = PopToken(parms);
            }
            if (model is { PlaysBall: true } && !shipGiven)
                ship = BallShip(freq);

            string name = parms.Trim().ToString();
            if (name.Length == 0)
                name = "Bot";

            // Create the fake in spectator mode, then change it into a real ship via the Game module.
            // CreateFakePlayer sets player.Ship as a raw field and sends the "entering" packet (so the
            // bot appears in the player list), but it never announces a ship to clients — so without
            // the ship change below, clients render no ship. SetShipAndFreq broadcasts the S2C
            // ship-change packet that makes clients draw the ship, and it only fires on an actual
            // change, which is why we must start in spec. (This mirrors how the Replay module and real
            // players get into a ship: enter as spec, then ship-change.)
            Player? botPlayer = _fake.CreateFakePlayer(name, arena, ShipType.Spec, freq);
            if (botPlayer is null)
            {
                _chat.SendMessage(player, "Bots: failed to create fake player.");
                return;
            }

            _game.SetShipAndFreq(botPlayer, ship, freq);

            // Spawn where the commanding player is, so it's immediately visible (fallback: map centre).
            short spawnX = player.Position.X != 0 ? player.Position.X : (short)(512 * 16);
            short spawnY = player.Position.Y != 0 ? player.Position.Y : (short)(512 * 16);

            // The world and bot list are owned by the arena's thread; build the world (if needed) and add
            // the bot there. CreateFakePlayer/SetShipAndFreq above are player-lifecycle work that belongs on
            // this (command) thread; only the simulation/bot-list mutation crosses over.
            Player caller = player;
            if (!_arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                EnsureWorld(arena, ad);
                if (ad.World is null)
                {
                    _chat.SendMessage(caller, "Bots: could not build a physics world (client settings unavailable for this arena).");
                    _fake.EndFaked(botPlayer);
                    return;
                }

                ReplayController world = ad.World;
                if (model is not null && WhyNotLearned(ad, arena, model, ship) is string whyNot)
                {
                    _chat.SendMessage(caller, $"Bots: not spawned: {whyNot}.");
                    _fake.EndFaked(botPlayer);
                    return;
                }

                int slot = world.GetOrAllocateShipSlot(new ID(botPlayer.Id));
                if (slot <= 0)
                {
                    _chat.SendMessage(caller, "Bots: the simulation has no ship slot left in this arena.");
                    _fake.EndFaked(botPlayer);
                    return;
                }

                C2S_PositionPacket spawn = new() { X = spawnX, Y = spawnY };
                world.EnqueueCommand(PhysicsAdapter.ShipAddCommand(slot, world.CurrentTick + 1, botPlayer.Id, ship, freq, in spawn));

                ad.AddedShipIds.Add(botPlayer.Id);
                ad.PlayerById[botPlayer.Id] = botPlayer;
                ad.Bots.Add(new Bot { Player = botPlayer, ShipSlot = slot, Brain = brain, Label = label, SimShip = ship, SimFreq = freq });
                Volatile.Write(ref ad.RosterChanged, 1);

                _chat.SendMessage(caller, $"Bots: spawned '{name}' ({brainLabel}, {ship}, freq {freq}).");
            }, arena))
            {
                _chat.SendMessage(player, "Bots: could not queue the spawn on the arena's thread.");
                _fake.EndFaked(botPlayer);
            }
        }

        private static readonly string[] ShipNames = ["warbird", "javelin", "spider", "leviathan", "terrier", "weasel", "lancaster", "shark"];

        // The ship a token names: a ship's name or the start of one, at least three letters ("jav", "levi"), any case.
        private static bool TryParseShip(ReadOnlySpan<char> token, out ShipType ship)
        {
            if (token.Length >= 3)
            {
                for (int i = 0; i < ShipNames.Length; i++)
                {
                    if (ShipNames[i].AsSpan().StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    {
                        ship = (ShipType)i;
                        return true;
                    }
                }
            }

            ship = ShipType.Warbird;
            return false;
        }

        // First whitespace-delimited token of a parameter span (empty if none).
        private static ReadOnlySpan<char> PeekToken(ReadOnlySpan<char> s)
        {
            s = s.TrimStart();
            int sp = s.IndexOf(' ');
            return sp < 0 ? s : s[..sp];
        }

        // The remainder after the first token (empty if none).
        private static ReadOnlySpan<char> PopToken(ReadOnlySpan<char> s)
        {
            s = s.TrimStart();
            int sp = s.IndexOf(' ');
            return sp < 0 ? default : s[(sp + 1)..].TrimStart();
        }

        #region Turrets

        /// <summary>Longest range a turret may be given (tiles): the whole map.</summary>
        private const int MaxTurretRangeTiles = 1024;

        Player? IBotTurrets.SpawnTurret(Arena arena, BotTurretOptions options)
        {
            if (arena is null || options is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad) || !ad.Attached)
                return null;

            if (!IsValidTurret(options, out string? problem))
            {
                _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, $"Turret not spawned: {problem}.");
                return null;
            }

            return SpawnTurret(arena, ad, options, caller: null);
        }

        bool IBotTurrets.RemoveTurret(Player turret)
        {
            if (turret is null || !_turrets.TryGetValue(turret, out TurretState? state)
                || !state.Arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return false;

            // The bot list and sim are owned by the arena's thread; remove there.
            return _arenaLoop.QueueArenaWorkItem(state.Arena, _ =>
            {
                Bot? bot = FindBot(ad, turret.Id);
                if (bot is not null && bot.Player == turret && bot.Turret == state)
                    RemoveBot(ad, bot, endFake: true);
            }, state.Arena);
        }

        bool IBotTurrets.TryGetDamageLeft(Player turret, out int damageLeft)
        {
            if (turret is not null && _turrets.TryGetValue(turret, out TurretState? state))
            {
                damageLeft = state.DamageLeft;
                return true;
            }

            damageLeft = 0;
            return false;
        }

        // Whether the options make a turret; if not, what is wrong with them.
        private static bool IsValidTurret(BotTurretOptions o, out string? problem)
        {
            problem = o.Damage <= 0 ? "its damage must be at least 1"
                : !o.Bullets && !o.Bombs ? "it has nothing to fire (neither bullets nor bombs)"
                : o.RangeTiles < 1 ? "its range must be at least 1 tile"
                : o.BombRangeTiles < 0 ? "its bomb range cannot be negative"
                : o.Repels < 0 ? "its repel count cannot be negative"
                : o.X < 0 || o.X > 1023 || o.Y < 0 || o.Y > 1023 ? $"its position ({o.X},{o.Y}) is off the map"
                : o.Freq < 0 || o.Freq > 9999 ? $"its freq {o.Freq} is not 0-9999"
                : o.Ship == ShipType.Spec ? "a spectator cannot be a turret"
                : null;
            return problem is null;
        }

        /// <summary>
        /// Puts a turret into the arena: its fake player now (on this thread), its ship into the sim on the arena's
        /// thread — added, made a turret pinned at the centre of its tile, its repels set to the count asked for.
        /// </summary>
        /// <param name="caller">Who to tell how it went (a command's caller); null = log it instead.</param>
        /// <returns>The turret's player, or null if it could not be made.</returns>
        private Player? SpawnTurret(Arena arena, ArenaData ad, BotTurretOptions o, Player? caller)
        {
            BotProfile profile = ProfileNamed(arena, o.Profile, out _);
            TurretBrain brain = new(new TurretSettings
            {
                Bullets = o.Bullets,
                Bombs = o.Bombs,
                RangeTiles = Math.Min(o.RangeTiles, MaxTurretRangeTiles),
                BombRangeTiles = Math.Min(o.BombRangeTiles, MaxTurretRangeTiles),
                Repels = o.Repels > 0,
            }, profile);

            string name = string.IsNullOrWhiteSpace(o.Name) ? "Turret" : o.Name.Trim();

            // As ?spawnbot: create the fake in spectator mode, then put it in its ship, which is what makes clients
            // draw it.
            Player? botPlayer = _fake.CreateFakePlayer(name, arena, ShipType.Spec, o.Freq);
            if (botPlayer is null)
            {
                ReportTurret(arena, caller, $"could not create the turret '{name}'.", LogLevel.Warn);
                return null;
            }

            _game.SetShipAndFreq(botPlayer, o.Ship, o.Freq);

            TurretState state = new() { Arena = arena, DamageLeft = o.Damage };
            _turrets[botPlayer] = state;

            // The centre of its tile, in pixels.
            C2S_PositionPacket spawn = new() { X = (short)(o.X * 16 + 8), Y = (short)(o.Y * 16 + 8) };
            string description = $"{(o.Bullets && o.Bombs ? "bullets+bombs" : o.Bullets ? "bullets" : "bombs")}, range {o.RangeTiles}"
                + (o.Bullets && o.Bombs ? $" (bombs beyond {(o.BombRangeTiles > 0 ? o.BombRangeTiles : Math.Max(1, o.RangeTiles / 2))})" : "")
                + $", {o.Damage} damage, {o.Repels} repels, {profile.Name}, {o.Ship}, freq {o.Freq}, at ({o.X},{o.Y})";

            if (!_arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                EnsureWorld(arena, ad);
                if (ad.World is not ReplayController world)
                {
                    FailTurret("could not build a physics world (client settings unavailable for this arena)");
                    return;
                }

                int slot = world.GetOrAllocateShipSlot(new ID(botPlayer.Id));
                if (slot <= 0)
                {
                    FailTurret("the simulation has no ship slot left in this arena");
                    return;
                }

                uint tick = world.CurrentTick + 1;
                PhysicsCommand add = PhysicsAdapter.ShipAddCommand(slot, tick, botPlayer.Id, o.Ship, o.Freq, in spawn);
                world.EnqueueCommand(add);
                world.EnqueueCommand(PhysicsAdapter.TurretCommand(slot, tick, o.Damage, pinned: true, add.Position));

                // Exactly the repels asked for, whatever the ship starts with: all taken away, then that many given
                // (up to the ship's maximum).
                world.EnqueueCommand(PhysicsAdapter.PrizeAwardCommand(slot, tick, QS.Networking.Protocols.Game.Enums.PrizeTypes.Repel, 255, negative: true));
                if (o.Repels > 0)
                    world.EnqueueCommand(PhysicsAdapter.PrizeAwardCommand(slot, tick, QS.Networking.Protocols.Game.Enums.PrizeTypes.Repel, o.Repels, negative: false));

                ad.AddedShipIds.Add(botPlayer.Id);
                ad.PlayerById[botPlayer.Id] = botPlayer;
                ad.Bots.Add(new Bot
                {
                    Player = botPlayer,
                    ShipSlot = slot,
                    Brain = brain,
                    Label = new("turret", null, profile.Name, caller is not null ? "?spawnturret" : "placement"),
                    SimShip = o.Ship,
                    SimFreq = o.Freq,
                    Turret = state,
                });
                Volatile.Write(ref ad.RosterChanged, 1);

                ReportTurret(arena, caller, $"spawned turret '{name}' ({description}).", LogLevel.Info);
            }, arena))
            {
                FailTurret("could not queue the spawn on the arena's thread");
                return null;
            }

            return botPlayer;

            void FailTurret(string why)
            {
                _turrets.TryRemove(botPlayer, out _);
                _fake.EndFaked(botPlayer);
                ReportTurret(arena, caller, $"turret '{name}' not spawned: {why}.", LogLevel.Warn);
            }
        }

        // Tells a command's caller how a turret spawn went, or logs it when there is none.
        private void ReportTurret(Arena arena, Player? caller, string message, LogLevel level)
        {
            if (caller is not null)
                _chat.SendMessage(caller, $"Bots: {message}");
            else
                _logManager.LogA(level, nameof(BotsModule), arena, $"Turrets: {message}");
        }

        // Each pump: the damage each turret can still take (for IBotTurrets.TryGetDamageLeft), and the destroyed ones
        // removed once their explosion has played (the death countdown has run out). Arena thread.
        private void UpdateTurrets(ArenaData ad, ReplayController world)
        {
            List<Bot>? gone = null;
            foreach (Bot bot in ad.Bots)
            {
                if (bot.Turret is not TurretState turret)
                    continue;

                ref readonly ShipState s = ref world.Canonical.Ships[bot.ShipSlot];
                if (!turret.Destroyed)
                {
                    if (s.IsTurret) // not before the sim has taken the turret command
                        turret.DamageLeft = (int)Math.Min(int.MaxValue, (s.TurretDamageLeft1000 + 999) / 1000);
                }
                else if (s.DeathRemainingTimer == 0)
                {
                    (gone ??= []).Add(bot);
                }
            }

            if (gone is not null)
                foreach (Bot bot in gone)
                    RemoveBot(ad, bot, endFake: true);
        }

        // The named bot profile (easy, medium, hard, or an arena [BotProfile-<name>] section); the arena's medium if the
        // name is null or not a profile. `known` = the name was one.
        private BotProfile ProfileNamed(Arena arena, string? name, out bool known)
        {
            known = false;
            if (!string.IsNullOrWhiteSpace(name) && arena.Cfg is ConfigHandle ch
                && BotProfileConfig.TryGet(_configManager, ch, name.Trim(), out BotProfile named))
            {
                known = true;
                return named;
            }

            ReadOnlySpan<char> medium = "medium";
            return TakeProfile(arena, ref medium);
        }

        // "bullets" (or "guns"), "bombs" or "both".
        private static bool TryParseTurretWeapons(ReadOnlySpan<char> text, out bool bullets, out bool bombs)
        {
            text = text.Trim();
            bullets = text.Equals("bullets", StringComparison.OrdinalIgnoreCase) || text.Equals("guns", StringComparison.OrdinalIgnoreCase)
                || text.Equals("both", StringComparison.OrdinalIgnoreCase);
            bombs = text.Equals("bombs", StringComparison.OrdinalIgnoreCase) || text.Equals("both", StringComparison.OrdinalIgnoreCase);
            return bullets || bombs;
        }

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "<damage> [weapons=bullets|bombs|both] [range=<tiles>] [bombrange=<tiles>] [repels=<n>] [profile=<name>] [ship=<ship>] [freq=<freq>] [<name>]",
            Description = """
                Places a turret at your position (the map centre if you are spectating): a bot that
                never moves, turns to the nearest enemy within range and fires at it. It dies only
                once it has taken <damage> damage; hits do not lower its energy, which only decides
                when it can fire. A destroyed turret is gone for good.
                weapons: bullets (the default), bombs, or both: bullets within bombrange, bombs beyond.
                range: how far it fires, in tiles (default 30). bombrange: default half the range.
                repels: how many repels it gets (default 0, up to the ship's maximum); it repels fire
                on its way while it has any. profile: easy, medium (default), hard, or an arena
                [BotProfile-<name>] section: its aim. ship: a ship's name or first three letters or
                more (default Warbird). freq: 0 to 9999, default 0; it fires at other freqs.
                name: the rest of the line, default Turret.
                Example: ?spawnturret 3000 weapons=both range=40 repels=2 freq=1 North Gun
                Only works in arenas that attach SS.Bots.BotsModule. ?killbots removes turrets too.
                """)]
        private void Command_spawnturret(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (!ad.Attached)
            {
                _chat.SendMessage(player, "Bots: this arena has no bots. Add SS.Bots.BotsModule to its Modules:AttachModules.");
                return;
            }

            ReadOnlySpan<char> parms = parameters.Trim();
            if (!int.TryParse(PeekToken(parms), out int damage) || damage <= 0)
            {
                _chat.SendMessage(player, "Bots: give the turret's damage first (how much damage destroys it), e.g. ?spawnturret 3000.");
                return;
            }
            parms = PopToken(parms);

            // The position it is placed at: the caller's tile, or the map centre for a spectator.
            short x = player.Position.X != 0 ? (short)(player.Position.X / 16) : (short)512;
            short y = player.Position.Y != 0 ? (short)(player.Position.Y / 16) : (short)512;
            BotTurretOptions options = new() { X = x, Y = y, Damage = damage };

            // key=value options, then the name.
            while (PeekToken(parms) is { Length: > 0 } token && token.IndexOf('=') is int eq and > 0)
            {
                ReadOnlySpan<char> key = token[..eq];
                ReadOnlySpan<char> value = token[(eq + 1)..];
                bool ok = true;
                if (key.Equals("weapons", StringComparison.OrdinalIgnoreCase))
                {
                    ok = TryParseTurretWeapons(value, out bool bullets, out bool bombs);
                    options = options with { Bullets = bullets, Bombs = bombs };
                }
                else if (key.Equals("range", StringComparison.OrdinalIgnoreCase))
                {
                    ok = int.TryParse(value, out int range);
                    options = options with { RangeTiles = range };
                }
                else if (key.Equals("bombrange", StringComparison.OrdinalIgnoreCase))
                {
                    ok = int.TryParse(value, out int bombRange);
                    options = options with { BombRangeTiles = bombRange };
                }
                else if (key.Equals("repels", StringComparison.OrdinalIgnoreCase))
                {
                    ok = int.TryParse(value, out int repels);
                    options = options with { Repels = repels };
                }
                else if (key.Equals("profile", StringComparison.OrdinalIgnoreCase))
                {
                    ProfileNamed(arena, value.ToString(), out ok);
                    options = options with { Profile = value.ToString() };
                }
                else if (key.Equals("ship", StringComparison.OrdinalIgnoreCase))
                {
                    ok = TryParseShip(value, out ShipType ship);
                    options = options with { Ship = ship };
                }
                else if (key.Equals("freq", StringComparison.OrdinalIgnoreCase))
                {
                    ok = short.TryParse(value, out short freq);
                    options = options with { Freq = freq };
                }
                else
                {
                    _chat.SendMessage(player, $"Bots: unknown turret option '{key}'. See ?help spawnturret.");
                    return;
                }

                if (!ok)
                {
                    _chat.SendMessage(player, $"Bots: '{value}' is not a valid {key}. See ?help spawnturret.");
                    return;
                }

                parms = PopToken(parms);
            }

            options = options with { Name = parms.Trim().ToString() };
            if (!IsValidTurret(options, out string? problem))
            {
                _chat.SendMessage(player, $"Bots: turret not spawned: {problem}.");
                return;
            }

            SpawnTurret(arena, ad, options, caller: player);
        }

        [ConfigHelp("Turrets", "Placements", ConfigScope.Arena,
            Description = "Turrets placed when the arena starts, as a comma-separated list of names. Each name has a " +
                "[Turret-<name>] section: X, Y (tiles, required), Damage (energy it takes to destroy it, required), " +
                "Weapons (bullets, bombs or both; default bullets), Range (tiles, default 30), BombRange (tiles: with " +
                "both, bombs beyond it; default half the range), Repels (default 0), Profile (easy, medium, hard or a " +
                "[BotProfile-<name>] section; default medium), Ship (default Warbird), Freq (default 0), Name " +
                "(default Turret). Needs SS.Bots.BotsModule attached to the arena.")]
        private void SpawnConfigTurrets(Arena arena)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad) || !ad.Attached || arena.Cfg is not ConfigHandle ch)
                return;

            string? placements = _configManager.GetStr(ch, "Turrets", "Placements");
            if (string.IsNullOrWhiteSpace(placements))
                return;

            int spawned = 0;
            foreach (string placement in placements.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!TryReadTurretPlacement(arena, ch, placement, out BotTurretOptions? options, out string? problem))
                {
                    _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, $"Turrets: [Turret-{placement}] not placed: {problem}.");
                    continue;
                }

                if (SpawnTurret(arena, ad, options, caller: null) is not null)
                    spawned++;
            }

            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, $"Turrets: placing {spawned} turret(s) from the arena's config.");
        }

        // A [Turret-<name>] section, as turret options.
        private bool TryReadTurretPlacement(Arena arena, ConfigHandle ch, string placement,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BotTurretOptions? options, out string? problem)
        {
            options = null;
            string section = $"Turret-{placement}";

            int x = _configManager.GetInt(ch, section, "X", -1);
            int y = _configManager.GetInt(ch, section, "Y", -1);
            int damage = _configManager.GetInt(ch, section, "Damage", 0);
            if (x < 0 || y < 0)
            {
                problem = "X and Y (tiles) are required";
                return false;
            }

            bool bullets = true, bombs = false;
            string? weapons = _configManager.GetStr(ch, section, "Weapons");
            if (!string.IsNullOrWhiteSpace(weapons) && !TryParseTurretWeapons(weapons, out bullets, out bombs))
            {
                problem = $"Weapons '{weapons}' is not bullets, bombs or both";
                return false;
            }

            ShipType ship = ShipType.Warbird;
            string? shipName = _configManager.GetStr(ch, section, "Ship");
            if (!string.IsNullOrWhiteSpace(shipName) && !TryParseShip(shipName.Trim(), out ship))
            {
                problem = $"Ship '{shipName}' is not a ship";
                return false;
            }

            string? profile = _configManager.GetStr(ch, section, "Profile");
            if (!string.IsNullOrWhiteSpace(profile))
            {
                ProfileNamed(arena, profile, out bool known);
                if (!known)
                {
                    problem = $"Profile '{profile}' is not easy, medium, hard or a [BotProfile-{profile.Trim()}] section";
                    return false;
                }
            }

            options = new BotTurretOptions
            {
                X = (short)Math.Min(x, short.MaxValue),
                Y = (short)Math.Min(y, short.MaxValue),
                Damage = damage,
                Bullets = bullets,
                Bombs = bombs,
                RangeTiles = _configManager.GetInt(ch, section, "Range", 30),
                BombRangeTiles = _configManager.GetInt(ch, section, "BombRange", 0),
                Repels = _configManager.GetInt(ch, section, "Repels", 0),
                Profile = profile,
                Ship = ship,
                Freq = (short)Math.Clamp(_configManager.GetInt(ch, section, "Freq", 0), short.MinValue, short.MaxValue),
                Name = _configManager.GetStr(ch, section, "Name"),
            };
            if (IsValidTurret(options, out problem))
                return true;
            options = null;
            return false;
        }

        #endregion

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = null,
            Description = """
                Removes every server-side bot in your arena (those from ?spawnbot, ?spawnturret, ?loadtest, turret
                placements and the arena's bot count). An arena with a bot count stops keeping bots until
                ?botcount reset, or until it restarts.
                """)]
        private void Command_killbots(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            // The bot list and sim are owned by the arena's thread; remove there.
            Player caller = player;
            if (!_arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                // The bots the arena keeps by itself would be back within a second: stop keeping them, and call off any
                // on their way.
                bool kept = (ad.CountOverride >= 0 ? ad.CountOverride : ad.CountConfig?.Count ?? 0) > 0;
                if (kept)
                    ad.CountOverride = 0;
                ad.CountRequest = null;

                int count = RemoveAllBots(ad);
                _chat.SendMessage(caller, $"Bots: removed {count} bot(s).{(kept ? " The arena's bot count is now 0; ?botcount reset brings its bots back." : "")}");
            }, arena))
            {
                _chat.SendMessage(player, "Bots: could not queue the removal on the arena's thread.");
            }
        }

        /// <summary>
        /// Removes every bot in an arena. Must run on the arena's thread (it mutates the sim and bot list);
        /// callers on another thread route it through <see cref="IArenaLoop.QueueArenaWorkItem"/>.
        /// </summary>
        /// <param name="ad">The arena's data.</param>
        /// <returns>How many bots were removed.</returns>
        private int RemoveAllBots(ArenaData ad)
        {
            int count = ad.Bots.Count;

            while (ad.Bots.Count > 0)
                RemoveBot(ad, ad.Bots[^1], endFake: true);

            return count;
        }

        /// <summary>
        /// Removes one bot: its ship leaves the sim and its slot is let go. Must run on the arena's thread.
        /// </summary>
        /// <param name="endFake">Also end its fake player. False for a bot that is already leaving the arena.</param>
        private void RemoveBot(ArenaData ad, Bot bot, bool endFake)
        {
            ad.Bots.Remove(bot);

            int id = bot.Player.Id;
            if (ad.World is ReplayController world)
            {
                world.EnqueueCommand(PhysicsAdapter.ShipRemoveCommand(bot.ShipSlot, world.CurrentTick + 1));
                world.ReleaseShipSlot(new ID(id)); // after the removal; held for one more horizon
            }

            ad.PlayerById.Remove(id);
            ad.AddedShipIds.Remove(id);
            Volatile.Write(ref ad.RosterChanged, 1);

            if (bot.Turret is not null)
                _turrets.TryRemove(bot.Player, out _);

            if (endFake)
            {
                LetGo(ad, bot.Player);
                _fake.EndFaked(bot.Player);
            }
        }

        /// <summary>
        /// Drops the balls and flags a bot carries, before its fake player ends. The ball and flag modules let go of what a player
        /// carries when the player leaves the arena, but ending a fake player does not tell them it left: a ball would stay carried by
        /// a player that is gone, out of everyone's reach until the arena restarts.
        /// </summary>
        private void LetGo(ArenaData ad, Player player)
        {
            if (player.Arena is not Arena arena)
                return;

            if (ad.Balls is not null && ad.Balls.TryGetBallSettings(arena, out BallSettings settings))
            {
                for (int ballId = 0; ballId < settings.BallCount; ballId++)
                {
                    if (!ad.Balls.TryGetBallData(arena, ballId, out BallData ball) || ball.State != BallState.Carried || ball.Carrier != player)
                        continue;

                    // As for a player who leaves: the ball lies still where the carrier was, and belongs to nobody.
                    ServerTick now = ServerTick.Now;
                    BallData loose = new()
                    {
                        State = BallState.OnMap,
                        X = player.Position.X,
                        Y = player.Position.Y,
                        Carrier = null,
                        Time = now,
                        LastUpdate = now,
                    };
                    if (ad.Balls.TryPlaceBall(arena, (byte)ballId, ref loose))
                        BallShootCallback.Fire(arena, arena, player, (byte)ballId); // the carry is over, for stats and the like
                }
            }

            ad.CarryFlags?.TryDropFlags(player);
        }

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "<bots per arena> [arena count] [combat] | stop",
            Description = """
                Spawns bots to generate load for performance measurement, and reports what it did.
                Bots are spread over a wide area of each map rather than spawned on top of the caller,
                because the cost being measured depends on how many of them are in view of each other.
                Give an arena count to spread the load over that many arenas; only arenas that are
                running and have this module attached are used. Add 'combat' to have them fight
                rather than orbit, which drives the weapon and kill paths at the cost of a noisier and
                less repeatable run. Use ?loadtest stop to remove them all.
                """)]
        private void Command_loadtest(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            ReadOnlySpan<char> parms = parameters.Trim();

            if (parms.Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                Command_loadtest_Stop(player);
                return;
            }

            if (!int.TryParse(PeekToken(parms), out int botsPerArena) || botsPerArena <= 0)
            {
                _chat.SendMessage(player, "Bots: usage is ?loadtest <bots per arena> [arena count] [combat], or ?loadtest stop.");
                return;
            }

            parms = PopToken(parms);

            int arenaCount = 1;
            if (int.TryParse(PeekToken(parms), out int parsedArenaCount) && parsedArenaCount > 0)
            {
                arenaCount = parsedArenaCount;
                parms = PopToken(parms);
            }

            bool combat = PeekToken(parms).Equals("combat", StringComparison.OrdinalIgnoreCase);

            // Collect the arenas to load, starting with the caller's so that a plain "?loadtest 100"
            // does the obvious thing.
            List<Arena> targetArenas = new(arenaCount);

            if (player.Arena is not null && player.Arena.TryGetExtraData(_adKey, out ArenaData? callerAd) && callerAd.Attached)
                targetArenas.Add(player.Arena);

            if (targetArenas.Count < arenaCount)
            {
                _arenaManager.Lock();

                try
                {
                    foreach (Arena candidate in _arenaManager.Arenas)
                    {
                        if (targetArenas.Count >= arenaCount)
                            break;

                        if (candidate.Status == ArenaState.Running
                            && !targetArenas.Contains(candidate)
                            && candidate.TryGetExtraData(_adKey, out ArenaData? candidateAd)
                            && candidateAd.Attached)
                        {
                            targetArenas.Add(candidate);
                        }
                    }
                }
                finally
                {
                    _arenaManager.Unlock();
                }
            }

            if (targetArenas.Count == 0)
            {
                _chat.SendMessage(player, "Bots: no arena available. Attach this module to an arena first (Modules:AttachModules).");
                return;
            }

            int spawned = 0;
            foreach (Arena arena in targetArenas)
            {
                spawned += SpawnLoadTestBots(arena, botsPerArena, combat);
            }

            _chat.SendMessage(player, $"Bots: spawned {spawned} {(combat ? "combat" : "orbit")} bot(s) across {targetArenas.Count} arena(s).");

            int requested = botsPerArena * targetArenas.Count;
            if (spawned < requested)
                _chat.SendMessage(player, $"Bots: wanted {requested} but the simulation ran out of ship slots. Spread the load over more arenas.");

            if (targetArenas.Count < arenaCount)
                _chat.SendMessage(player, $"Bots: wanted {arenaCount} arenas but only {targetArenas.Count} had this module attached.");

            _logManager.LogM(LogLevel.Info, nameof(BotsModule), $"Load test spawned {spawned} bot(s) across {targetArenas.Count} arena(s).");
        }

        private void Command_loadtest_Stop(Player player)
        {
            // Snapshot the attached arenas under the arena-manager lock, then act on each outside it — the
            // bot removal runs on each arena's own thread, so we must not hold the arena-manager lock across
            // the wait for it.
            List<Arena> arenas = new();
            _arenaManager.Lock();
            try
            {
                foreach (Arena arena in _arenaManager.Arenas)
                    if (arena.TryGetExtraData(_adKey, out _))
                        arenas.Add(arena);
            }
            finally
            {
                _arenaManager.Unlock();
            }

            int removed = 0;
            int arenasCleared = 0;

            foreach (Arena arena in arenas)
            {
                if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                    continue;

                int count = 0;
                if (!_arenaLoop.QueueArenaWorkItem(arena, _ => count = RemoveAllBots(ad), arena))
                    continue;

                _arenaLoop.WaitForArenaWorkItemDrain(arena); // so 'count' is populated before we read it
                if (count > 0)
                {
                    removed += count;
                    arenasCleared++;
                }
            }

            _chat.SendMessage(player, $"Bots: load test stopped, removed {removed} bot(s) from {arenasCleared} arena(s).");
            _logManager.LogM(LogLevel.Info, nameof(BotsModule), $"Load test stopped, removed {removed} bot(s) from {arenasCleared} arena(s).");
        }

        /// <summary>
        /// Spawns load test bots scattered across an arena's map.
        /// </summary>
        /// <remarks>
        /// Every bot gets an <see cref="OrbitBrain"/>. It thrusts while turning, which produces a
        /// tight loop riding on a persistent line of travel, and it bounces off whatever it meets, so the
        /// population keeps moving and spreading out for as long as the test runs. A brain that flies
        /// straight would pile every bot against a wall within seconds, which both stops resembling play
        /// and makes the numbers depend on the map's wall layout instead of the load.
        /// </remarks>
        /// <param name="arena">The arena to spawn in.</param>
        /// <param name="count">How many bots to spawn.</param>
        /// <param name="combat">
        /// Whether the bots should fight. Combat bots fire and get killed, which drives the weapon and
        /// kill paths that orbiting bots never touch, at the cost of a noisier and less repeatable run.
        /// </param>
        /// <returns>How many bots were actually spawned.</returns>
        private int SpawnLoadTestBots(Arena arena, int count, bool combat)
        {
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return 0;

            // Create the fake players on this (command) thread — that is player-lifecycle work, which does
            // not belong on the arena thread. Adding them to the sim and bot list is arena state, so that
            // part is queued to the arena's thread below.
            const ShipType ship = ShipType.Warbird;
            ReadOnlySpan<char> medium = "medium";
            BotProfile profile = TakeProfile(arena, ref medium); // the arena's medium
            List<(Player player, short freq, IBotBrain brain)> pending = new(count);
            BotLabel label = combat ? new("combat", null, profile.Name, "load test") : new("orbit", null, null, "load test");
            for (int i = 0; i < count; i++)
            {
                // Combat bots are split across two freqs so that they have someone to fight. Orbiting
                // bots all sit on freq 0, since freq only adds noise when nobody is shooting.
                short freq = combat ? (short)(i % 2) : (short)0;

                Player? botPlayer = _fake.CreateFakePlayer($"LoadBot{i:D4}", arena, ShipType.Spec, freq);
                if (botPlayer is null)
                    break;

                _game.SetShipAndFreq(botPlayer, ship, freq);
                IBotBrain brain = combat ? new CombatBrain(profile) : new OrbitBrain();
                pending.Add((botPlayer, freq, brain));
            }

            if (pending.Count == 0)
                return 0;

            int spawned = 0;
            bool queued = _arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                EnsureWorld(arena, ad);
                ReplayController? world = ad.World;
                if (world is null)
                {
                    _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, "Load test could not create a physics world for this arena.");
                    foreach ((Player player, short _, IBotBrain _) in pending)
                        _fake.EndFaked(player);
                    return;
                }

                // Deliberately seeded from the arena name rather than the clock, so that repeating a load
                // test puts the bots in the same places. Comparing a measurement against an earlier run is
                // only meaningful if the spread of bots, and therefore how many are in view, is the same.
                uint random = (uint)arena.Name.GetHashCode() | 1u;

                for (int i = 0; i < pending.Count; i++)
                {
                    (Player botPlayer, short freq, IBotBrain brain) = pending[i];

                    // The simulation has a fixed number of ship slots (MaxShips) and answers 0 once they are
                    // gone, so a request for more bots than the arena can hold ends the run here. End the
                    // fakes that did not get a sim slot so they do not linger as shipless players.
                    int slot = world.GetOrAllocateShipSlot(new ID(botPlayer.Id));
                    if (slot <= 0)
                    {
                        _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                            $"Load test stopped at {spawned} bot(s): the simulation has no ship slots left.");

                        for (int j = i; j < pending.Count; j++)
                            _fake.EndFaked(pending[j].player);

                        break;
                    }

                    GetScatteredSpawn(arena, ref random, out short spawnX, out short spawnY);
                    C2S_PositionPacket spawn = new() { X = spawnX, Y = spawnY };
                    world.EnqueueCommand(PhysicsAdapter.ShipAddCommand(slot, world.CurrentTick + 1, botPlayer.Id, ship, freq, in spawn));

                    ad.AddedShipIds.Add(botPlayer.Id);
                    ad.PlayerById[botPlayer.Id] = botPlayer;
                    ad.Bots.Add(new Bot { Player = botPlayer, ShipSlot = slot, Brain = brain, Label = label, SimShip = ship, SimFreq = freq });

                    spawned++;
                }

                Volatile.Write(ref ad.RosterChanged, 1);
            }, arena);

            if (!queued)
            {
                foreach ((Player player, short _, IBotBrain _) in pending)
                    _fake.EndFaked(player);
                return 0;
            }

            _arenaLoop.WaitForArenaWorkItemDrain(arena); // so 'spawned' is populated before we read it
            return spawned;
        }

        /// <summary>
        /// Picks a spawn position on open ground, spread over the whole map.
        /// </summary>
        /// <remarks>
        /// Maps have enclosed areas, so a narrow spread would strand part of the population in them.
        /// Covering the full map means only a small share start enclosed and the rest disperse normally.
        /// </remarks>
        private void GetScatteredSpawn(Arena arena, ref uint random, out short x, out short y)
        {
            const int TileCount = 1024;      // maps are 1024 x 1024 tiles
            const int PixelsPerTile = 16;
            const int Margin = 8;            // keep clear of the map's solid border
            const int MaxAttempts = 64;

            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                short tileX = (short)(Margin + (NextRandom(ref random) % (TileCount - (Margin * 2))));
                short tileY = (short)(Margin + (NextRandom(ref random) % (TileCount - (Margin * 2))));

                // 0 means there is no tile there, i.e. open space.
                if ((byte)_mapData.GetTile(arena, new TileCoordinates(tileX, tileY)) == 0)
                {
                    x = (short)((tileX * PixelsPerTile) + (PixelsPerTile / 2));
                    y = (short)((tileY * PixelsPerTile) + (PixelsPerTile / 2));
                    return;
                }
            }

            // Every attempt hit something solid, which a real map should not manage. Fall back to the
            // centre rather than skipping the bot, so the requested load still gets generated.
            x = (short)(TileCount / 2 * PixelsPerTile);
            y = (short)(TileCount / 2 * PixelsPerTile);
        }

        /// <summary>
        /// Xorshift, so that a load test is reproducible without depending on the shared PRNG.
        /// </summary>
        private static uint NextRandom(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state;
        }

        #endregion

        #region Per-arena / per-bot data

        /// <summary>
        /// What a bot is, for ?listbots: its kind (combat, ball, learned, learned ball, turret, orbit, straight), the network that flies
        /// it (learned bots), its profile, where it came from (count, ?spawnbot, ?spawnturret, placement, load test), and why it is
        /// not what its arena asked for, if so (a standing bot meant to be learned that could not be).
        /// </summary>
        private sealed record BotLabel(string Kind, string? Model, string? Profile, string Origin, string? Note = null);

        private sealed class Bot
        {
            public required Player Player;
            public required int ShipSlot;
            public required IBotBrain Brain;
            public required BotLabel Label;
            public readonly NavAgent Nav = new(); // per-bot path follower
            public BotDecision Decision; // current intent (held between Think updates, executed each sim-pump)
            public BallView Ball;        // the ball situation built at the last Think, for per-tick Control
            public bool IsDead;          // sim ship is in its death/enter-delay window (re-read every pump tick)
            // Set when Think produces a fresh Decision; consumed on the next sim-pump so a one-shot action
            // (weapon fire, ball kick) happens ONCE per decision, not once per pump. The engine's fire delay
            // still governs the real cadence.
            public bool NewDecisionPending;
            // A per-tick brain's decision (ITickControlledBrain.Decisions) whose item key has been pressed: one item
            // per decision. Starts at a value no brain reports before its first decision.
            public uint ItemDecision = uint.MaxValue;

            /// <summary>Likewise for a key that is no weapon's (BotDecision.Key).</summary>
            public uint KeyDecision = uint.MaxValue;

            /// <summary>A key ?botkey asked this bot to press, until what came of it has been reported.</summary>
            public PendingTestKey? TestKey;

            // The bot's request for the ball (AskForBall): the ball record it was made for, when, and whether it is still on its way; and when the
            // bot has to let go of a ball it got.
            public BallRecord AskedRecord;
            public uint AskedTick;
            public bool CatchWaiting;
            public uint CarryEndsTick; // 0 = not known: it holds none, or was given it some other way

            // The ship and freq the sim was last given for this bot (at spawn, or by DrainShipChanges), so a server
            // ship/freq change it already has is not applied twice.
            public ShipType SimShip;
            public short SimFreq;

            // A throw being lined up (TryBotKick): the bot turns to the facing that sends the ball at KickTarget
            // and throws once it gets there, or at KickDeadline (a sim tick) at the latest.
            public bool KickPending;
            public Point KickTarget;
            public uint KickDeadline;

            // Weapon packet pending: set by CaptureBotFires when the sim committed a shot for this bot
            // (FireCommitted), and CLEARED when the send that carries the weapon goes out. A fire triggers an
            // immediate send that same pump, so this lives ~one pump.
            public bool FiredThisTick;

            // The ship as it was on the tick of the shot (its Report* snapshot — what Continuum's client sends),
            // the weapon word the sim built for it, and that tick, so the broadcast carries the shot exactly as it
            // was fired and backdates the packet Time to it (→ C2SLatency, so a traveling weapon fast-forwards to
            // our sim). Only read when FiredThisTick is set.
            public ShipState FireShip;
            public ushort FireWord;
            public uint FireTick;

            // Adaptive position-send state (mirrors Continuum's sub_43C920): we send at the base rate while the
            // bot's velocity or facing changes, back off (2x / 4x) while they hold, and send IMMEDIATELY on a
            // fire, a warp or a change of thrust. These track what the last packet carried.
            public bool HasSent;
            public uint LastSentTick;
            public Point LastSentVelocity;
            public int LastSentDirection;
            public uint LastSentFlashTick;
            public uint LastSentThrustChangeTick;

            // Set for a turret (IBotTurrets / ?spawnturret / [Turrets] placements): the state other threads read.
            public TurretState? Turret;

            // Set for one of the bots the arena keeps by itself ([Bots] Count): what it is and its place among them.
            public StandingBot? Standing;
        }

        /// <summary>A turret's state as other threads see it (<see cref="IBotTurrets"/>). Written on the arena's thread.</summary>
        private sealed class TurretState
        {
            public required Arena Arena;
            /// <summary>The damage it can still take, in whole energy, as of the arena's last pump.</summary>
            public volatile int DamageLeft;
            /// <summary>It has taken all its damage and died; it is removed once its explosion has played.</summary>
            public bool Destroyed;
        }

        // What the sim was last told about a real player's ship: its ship and freq (to tell which server changes
        // are new), and the toggles and bounty its packets last reported (relayed to the sim only when they change).
        private struct RealPlayerState
        {
            public ShipType Ship;
            public short Freq;
            public int LastToggles;
            public int LastBounty;
        }

        // The server's ruling on a death a real player's client reported, waiting for the pump.
        private readonly record struct KillVerdict(int KilledId, int KillerId, short Points, short FlagCount, sbyte Green, ServerTick Time);

        // A ship/freq change the server made, waiting for the pump.
        private readonly record struct ShipChange(Player Player, ShipType Ship, short Freq, ServerTick Time);

        // A player who left the arena, waiting for the pump.
        private readonly record struct Departure(Player Player, ServerTick Time);

        // The parts of the server's ball record that its ball packet carries, to tell when it changes.
        private readonly record struct BallRecord(BallState State, int CarrierId, short X, short Y, short XSpeed, short YSpeed, ServerTick Time);

        // A real player's position packet, copied off the callback's thread for the heartbeat to apply to
        // the sim on the arena thread. Carries the ship/freq too, since the ship may need adding on first
        // sighting. The Player reference is used to key PlayerById (for kill attribution).
        private readonly struct PositionInput
        {
            public readonly Player Player;
            public readonly ShipType Ship;
            public readonly short Freq;
            public readonly C2S_PositionPacket Packet;

            public PositionInput(Player player, ShipType ship, short freq, in C2S_PositionPacket packet)
            {
                Player = player;
                Ship = ship;
                Freq = freq;
                Packet = packet;
            }
        }

        /// <summary>DIAG (temporary): the bots' fighting over one report window, to compare brains and settings:
        /// shots that went out (FireCommitted), hits (WeaponHit by a bot's weapon; a bomb counts each ship its blast
        /// reaches), kills and deaths of bots as the sim saw them, and the energy their shots cost.</summary>
        private struct BotCombatStats
        {
            public int BulletShots, BombShots, OtherShots;
            public int BulletHits, BombHits;
            // Items: those that went out (thor, burst, decoy, mine, repel), portals laid, bricks asked for, greens taken, and the
            // rocket and warp keys pressed (the sim reports no event of its own for those).
            public int Thors, Bursts, Decoys, Mines, Repels, Portals, Bricks, Greens, RocketKeys, WarpKeys;
            public int Kills, Deaths;
            public long EnergySpent1000;
        }

        private sealed class ArenaData : IResettable
        {
            /// <summary>Real players' position packets, produced on the callback's thread and consumed by the
            /// heartbeat on the arena thread. Lock-free so the hot position path never contends.</summary>
            public readonly ConcurrentQueue<PositionInput> PositionInputs = new();

            /// <summary>Bricks the server's brick module has placed, waiting to be handed to the sim. Filled by
            /// <c>Callback_BricksPlaced</c> (any thread), drained by the pump.</summary>
            public readonly ConcurrentQueue<BrickData> BrickInputs = new();

            /// <summary>Green pickups the server announced (anyone's), for the sim. See BotsModule.Greens.</summary>
            public readonly ConcurrentQueue<GreenInput> GreenInputs = new();

            /// <summary>Bricks currently in the sim: the external ID each was given and the sim tick it expires
            /// at, so its ID → slot mapping can be released afterwards. Arena-thread owned.</summary>
            public readonly List<(int ExternalId, uint ExpireTick)> ActiveBricks = new();

            /// <summary>Set once the "brick table is full" warning has been logged, cleared when a brick
            /// expires, so a flood of bricks logs it once rather than per brick. Arena-thread owned.</summary>
            public bool WarnedBricksFull;

            /// <summary>Whether this module is attached to the arena (Modules:AttachModules). The per-arena data
            /// exists in every arena, but only an attached arena runs the sim and feeds it players, so bots are only
            /// spawned in one. Set in AttachModule; cleared by the reset in DetachModule.</summary>
            public bool Attached;

            /// <summary>Whether the turrets the arena's config places ([Turrets] Placements) have been queued for
            /// spawning. Set by the first pump of a running arena; cleared by the reset in DetachModule.</summary>
            public bool ConfigTurretsQueued;

            /// <summary>Whether to log the debugging lines (Bots:Diagnostics). Read at AttachModule and when the arena's
            /// config changes.</summary>
            public volatile bool Diagnostics;

            /// <summary>The bots the arena keeps by itself ([Bots] Count): its settings. Read at AttachModule and when the
            /// arena's config changes. Arena-thread owned after that.</summary>
            public BotCountConfig? CountConfig;

            /// <summary>The count ?botcount (or ?killbots: 0) has put in place of the config's, or -1. Arena-thread
            /// owned.</summary>
            public int CountOverride = -1;

            /// <summary>When the count was last checked. Arena-thread owned.</summary>
            public ServerTick LastCountCheck;

            /// <summary>No bots are added for CountHoldTicks from CountHoldSince, after the sim could not take one;
            /// 0 ticks = no hold. Arena-thread owned.</summary>
            public ServerTick CountHoldSince;
            public int CountHoldTicks;

            /// <summary>The bots on their way, if any: set by the pump, read by the mainloop making them, cleared once they
            /// are in (or to call them off).</summary>
            public volatile BotCountRequest? CountRequest;

            /// <summary>Whether the bots could see each player in a ship, and the freq the player was on then (see
            /// PlaysAmongBots). Arena-thread owned.</summary>
            public readonly Dictionary<int, (short Freq, bool Seen)> SeenByBots = new();

            /// <summary>Bots whose carried-flag count the server's flag game has just changed. Filled by the
            /// flag callbacks (any thread), drained by the pump, which sends the sim the new count.</summary>
            public readonly ConcurrentQueue<Player> FlagChanges = new();

            /// <summary>The server's rulings on deaths that real players' clients reported (Callback_Kill), for
            /// the pump to give the sim. Any thread in, arena thread out.</summary>
            public readonly ConcurrentQueue<KillVerdict> KillVerdicts = new();

            /// <summary>Ship/freq changes the server made (Callback_ShipFreqChange), for the pump to give the sim.
            /// Any thread in, arena thread out.</summary>
            public readonly ConcurrentQueue<ShipChange> ShipChanges = new();

            /// <summary>Players who left the arena (Callback_PlayerAction), whose ships the pump takes out of the
            /// sim. Any thread in, arena thread out.</summary>
            public readonly ConcurrentQueue<Departure> Departures = new();

            /// <summary>1 when a player has entered or left the arena since the sim was last told the head count
            /// (SyncArenaPlayerCount). Set from any thread; read and cleared by the pump.</summary>
            public int RosterChanged;

            /// <summary>The head count the sim was last given, or -1. Arena-thread owned.</summary>
            public int SentPlayerCount = -1;

            /// <summary>The arena settings (the client-settings bytes) the sim was last given, to notice a change
            /// (SyncSettings). Null until the world is built. Arena-thread owned.</summary>
            public byte[]? AppliedSettings;

            /// <summary>Real players with a ship in the sim, by player id: what the sim was last told about them.
            /// Arena-thread owned.</summary>
            public readonly Dictionary<int, RealPlayerState> RealPlayers = new();

            /// <summary>The server ball record the sim was last given (see ReconcileBallToSim). Arena-thread owned.</summary>
            public BallRecord LastBallRecord;

            /// <summary>Set once the "no ship slot left" warning has been logged. Arena-thread owned.</summary>
            public bool WarnedShipsFull;

            /// <summary>The arena's authoritative simulation, or null until a world can be built.</summary>
            public ReplayController? World;

            /// <summary>Buffers combat events emitted during <see cref="ReplayController.Tick"/>.</summary>
            public PhysicsEventCollector? EventCollector;

            /// <summary>What has been seen of every ship's energy and of who hit whom, for the bots; built alongside
            /// <see cref="World"/>. Arena-thread owned.</summary>
            public FightWatch? Watch;

            /// <summary>The arena's navigation service, built alongside <see cref="World"/>.</summary>
            public INavigation? Nav;

            /// <summary>The arena's carry-flag game, if one is running — used to sync carried-flag counts
            /// into the sim (for the flagger weapon boost) and to transfer flags on a kill. Null when the
            /// arena has no flag game. Acquired in EnsureWorld, released in DetachModule.</summary>
            public ICarryFlagGame? CarryFlags;

            /// <summary>The arena's ball game (Mode 3), if present. The sim OWNS the ball (physics + goal
            /// detection); we mirror it to this for real clients and record goals via TryReportGoal. Null when
            /// the arena has no balls. Acquired in EnsureWorld, released in Detach.</summary>
            public IBalls? Balls;

            /// <summary>Whom to tell of damage to a bot (see ReportDamage), if the module is loaded. Acquired and released as
            /// <see cref="Balls"/> is.</summary>
            public IWatchDamage? WatchDamage;

            /// <summary>The sim ball slot once seeded from the server ball, else -1.</summary>
            public int SimBallSlot = -1;

            /// <summary>The ball game as learned ball players see it; null until the arena has one of them (UseBallGame).</summary>
            public BallGame? BallGame;

            /// <summary>The bricks standing, and the sim tick each goes: for the ways round them.</summary>
            public readonly List<(BrickData Brick, uint ExpireTick)> BallBricks = new();

            /// <summary>How long a bot's request for the ball takes (<c>Bots:CatchDelay</c>), in ticks.</summary>
            public uint CatchDelayTicks;

            public readonly List<Bot> Bots = new();

            /// <summary>External IDs (player.Id) whose ship has been added to the sim.</summary>
            public readonly HashSet<int> AddedShipIds = new();

            /// <summary>External ID → <see cref="Player"/>, for both real players and bots in the sim.</summary>
            public readonly Dictionary<int, Player> PlayerById = new();

            /// <summary>DIAG (temporary): throttles the per-arena combat-state log. Arena-thread owned.</summary>
            public int DiagCounter;

            /// <summary>DIAG (temporary): rollback rebuilds (CanonicalRebuilt) counted since the last 1 Hz report,
            /// and the deepest REAL-PLAYER PACKET STALENESS (ticks, = how late the packet was when applied =
            /// ServerTick.Now - packet.Time at drain) seen in that window. Reset each report. Arena-thread owned.</summary>
            public int RebuildCount;
            public int MaxStaleTicks;

            /// <summary>DIAG (temporary): weapons the sim reported as added / removed / adjusted by rollbacks
            /// since the last 1 Hz report — [0..2] fired by real players, [3..5] fired by bots.</summary>
            public readonly int[] WeaponCorrections = new int[6];

            /// <summary>Commands the sim refused (PendingCommandsOverflow events) since the last once-a-second
            /// health check — bot steering or player input that never reached the sim, almost always because
            /// the command buffer is full. Warned about and reset by that check; RefusedLastSecond keeps the
            /// last count for the diagnostic line. Arena-thread owned.</summary>
            public int RefusedCommands;
            public int RefusedLastSecond;
            public uint LastHealthTick;

            /// <summary>Sim clock (see ArenaTimer_Pump). LastPumpTime = wall-clock time of the last pump;
            /// TickDebt = ticks the sim currently owes the wall clock; SkippedTicks = ticks written off
            /// because the sim could not keep up, since the last warning (SkippedTotal: since the world was
            /// built); LastOverloadWarnTick rate-limits that warning. Arena-thread owned.</summary>
            public ServerTick LastPumpTime;
            public int TickDebt;
            public int SkippedTicks;
            public int SkippedTotal;
            public uint LastOverloadWarnTick;

            /// <summary>The zone seeds this arena's sim was last given (see SyncSeeds), or null if none yet —
            /// compared by reference against the module's current set — and what SkippedTotal stood at then,
            /// so a later write-off of ticks is noticed and the seeds handed over again. Arena-thread owned.</summary>
            public ZoneSeeds? SeedsApplied;
            public int SeedsAppliedAtSkipped;

            /// <summary>The most tiles one bot path search may examine (<c>Bots:NavSearchLimit</c>). Read at
            /// AttachModule; applied to the nav grid when it is built.</summary>
            public int NavSearchLimit = GridNavigation.DefaultMaxSearchExpansions;

            /// <summary>The sim commands per tick the world's command buffer is sized for
            /// (<c>Bots:MaxCommandsPerTick</c>). Read at AttachModule; used when the world is built.</summary>
            public int MaxCommandsPerTick = DefaultMaxCommandsPerTick;

            /// <summary>DIAG/PERF (temporary): sim ticks run over the last report window (÷ PumpSamples =
            /// average ticks per pump).</summary>
            public long StepsSum;

            /// <summary>DIAG/PERF (temporary): per-pump wall-time over the last report window, in Stopwatch
            /// ticks — summed + worst + sample count. The key number the LoadClient test reads: how long the
            /// pump body (drain + think + sim + events + send) takes, and whether it fits the pump budget.</summary>
            public long PumpTimeSum;
            public long PumpTimeMax;
            public int PumpSamples;

            /// <summary>DIAG/PERF (temporary): where the pump's time went over the last report window, in
            /// Stopwatch ticks — draining inputs, the AI/nav Think, and the sim's own Tick calls. What is left
            /// of PumpTimeSum is steering, events and sends. SplitControl is the per-tick brains' Control calls
            /// (part of the steering).</summary>
            public long SplitDrain, SplitThink, SplitSim, SplitControl;

            /// <summary>DIAG (temporary): how the bots fought over the last BOTCOMBAT window.</summary>
            public BotCombatStats Combat;
            public uint LastCombatReportTick;

            // ---- Decoupled cadences (the 3-way split), in sim ticks. Read from [Bots] config at AttachModule. ----
            /// <summary>Sim ticks advanced per sim-pump (= SimPumpInterval / 10 ms).</summary>
            public uint PumpTicks = 2;
            /// <summary>Re-decide (Think) every this many ticks.</summary>
            public uint ThinkTicks = 10;
            /// <summary>Broadcast bot positions every this many ticks (fires are sent immediately regardless).</summary>
            public uint SendTicks = 2;
            /// <summary>Snapshot lane delays (ticks) this arena's controller was built with. The deepest
            /// (<c>Lanes[^1]</c>) is the rewind horizon; shown in the histogram so an op can line the lanes up
            /// against the distribution.</summary>
            public uint[] Lanes = [0, 15, 30, 50, 70];
            /// <summary>Whether the controller should re-seat its intermediate lanes from observed lag (lanes
            /// auto-derived and <c>Bots:LaneRetuneInterval</c> &gt; 0), with what options, and the interval in
            /// minutes for the log. Read from config at AttachModule; applied when the world is built.</summary>
            public bool AutoTuneLanes;
            public LaneAutoTuneOptions LaneTune;
            public int LaneRetuneMinutes;
            /// <summary>Saves mode (<c>Bots:SaveInterval</c> &gt; 0): how the saves are spaced (default = lanes mode,
            /// <see cref="Lanes"/> is then {0, horizon}); whether, how and how often (minutes, for the log) the switch
            /// point is re-tuned; the share of rewinds it should cover; and the SAVESTATS report interval (ticks, 0 =
            /// off) and when it last ran. Read from config at AttachModule; applied when the world is built.</summary>
            public SaveSpacing Saves;
            public bool AutoTuneSaves;
            public SaveSpacingAutoTuneOptions SaveTune;
            public int SaveRetuneMinutes;
            public int SaveCoverage = DefaultSaveRetuneCoverage;
            public uint SaveStatsIntervalTicks;
            public uint LastSaveStatsTick;
            /// <summary>Last tick Think / the 1 Hz diag / the staleness report ran at. Arena-thread owned.
            /// (Position SEND is now per-bot adaptive — see <see cref="Bot"/> — not a single arena cadence.)</summary>
            public uint LastThinkTick;
            public uint LastDiagTick;
            public uint LastStatsTick;
            /// <summary>Staleness histogram report interval in ticks (0 = off). Report every this many ticks.</summary>
            public uint StatsIntervalTicks;
            /// <summary>Staleness histogram slice WIDTH (ticks). Fixed-width slices from 0 to the horizon give the
            /// true staleness distribution independent of lane placement (so an op can decide WHERE to put a lane,
            /// not just which existing lane is busiest).</summary>
            public uint StatsBucketTicks = 5;
            /// <summary>Staleness histogram, by fixed <see cref="StatsBucketTicks"/>-wide slice: bucket i counts
            /// real-player packets whose staleness was in [i*W, (i+1)*W); the LAST bucket is the overflow (staler
            /// than the horizon → clamped/at risk of drops). Accumulated in DrainPositionInputs, reported as a
            /// cumulative distribution and reset by ReportStaleHistogram. Arena-thread owned.</summary>
            public long[] StaleBuckets = new long[16];

            /// <summary>(ball id, scorer id) goals already credited this heartbeat, so a ball resting on a goal
            /// tile — which re-emits GoalScored every sub-tick until removed — is only scored once. Cleared each
            /// ProcessEvents. Arena-thread owned.</summary>
            public readonly HashSet<long> GoalsThisTick = new();

            bool IResettable.TryReset()
            {
                while (PositionInputs.TryDequeue(out _)) { }
                while (BrickInputs.TryDequeue(out _)) { }
                while (GreenInputs.TryDequeue(out _)) { }
                while (FlagChanges.TryDequeue(out _)) { }
                while (KillVerdicts.TryDequeue(out _)) { }
                while (ShipChanges.TryDequeue(out _)) { }
                while (Departures.TryDequeue(out _)) { }
                RosterChanged = 0;
                SentPlayerCount = -1;
                AppliedSettings = null;
                RealPlayers.Clear();
                LastBallRecord = default;
                WarnedShipsFull = false;
                ActiveBricks.Clear();
                BallBricks.Clear();
                BallGame = null; // stopped in DetachModule
                CatchDelayTicks = 0;
                WarnedBricksFull = false;
                Attached = false;
                ConfigTurretsQueued = false;
                Diagnostics = false;
                CountConfig = null;
                CountOverride = -1;
                LastCountCheck = default;
                CountHoldSince = default;
                CountHoldTicks = 0;
                CountRequest = null;
                SeenByBots.Clear();
                World = null;
                EventCollector = null;
                Watch = null;
                Nav = null;
                SeedsApplied = null;
                SeedsAppliedAtSkipped = 0;
                CarryFlags = null; // released in DetachModule (needs the arena broker); nulled here for reuse
                Balls = null;      // released in DetachModule (needs the arena broker); nulled here for reuse
                WatchDamage = null; // likewise
                SimBallSlot = -1;
                Bots.Clear();
                AddedShipIds.Clear();
                PlayerById.Clear();
                DiagCounter = 0;
                RebuildCount = 0;
                RefusedCommands = 0;
                RefusedLastSecond = 0;
                LastHealthTick = 0;
                LastPumpTime = default;
                TickDebt = 0;
                SkippedTicks = 0;
                SkippedTotal = 0;
                LastOverloadWarnTick = 0;
                StepsSum = 0;
                MaxStaleTicks = 0;
                PumpTimeSum = 0;
                PumpTimeMax = 0;
                PumpSamples = 0;
                SplitDrain = SplitThink = SplitSim = SplitControl = 0;
                Combat = default;
                LastCombatReportTick = 0;
                LastThinkTick = 0;
                LastDiagTick = 0;
                LastStatsTick = 0;
                System.Array.Clear(StaleBuckets);
                GoalsThisTick.Clear();
                return true;
            }
        }

        #endregion
    }
}
