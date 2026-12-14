using System;
using System.Collections.Generic;
using System.Threading;
using QS.Bots;                        // ShipKey
using QS.Bots.Ai.PowerBall;           // BallCourt, BallWatch, BallCatch
using QS.Physics.Legacy;              // ReplayController, WorldState, PhysicsCommand, CommandKind
using QS.Physics.Legacy.Structs;      // ShipState
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;                // BrickData
using SS.Utilities;
using BallState = SS.Core.ComponentInterfaces.BallState; // server ball state (enum)

namespace SS.Bots
{
    // Playing the ball game: what the arena's learned ball players see of it (BallWatch), the bots' requests for the ball, and the keys
    // that are no weapon's. All of it runs on the arena's thread.
    public sealed partial class BotsModule
    {
        private const int DefaultCatchDelayMs = 60;

        /// <summary>How many threads work out the ways round a court beforehand (<see cref="BallCourt.WarmUp"/>): a second or so for minipub, some two
        /// minutes for the largest courts. A way asked for sooner is worked out on the spot, in up to 50 ms.</summary>
        private static readonly int s_warmUpThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

        /// <summary>An arena's ball game, as its learned ball players need it. Made with the first of them.</summary>
        private sealed class BallGame(BallWatch watch, CancellationTokenSource stop)
        {
            public readonly BallWatch Watch = watch;

            /// <summary>Stops the working out of the court's ways when the arena goes.</summary>
            public readonly CancellationTokenSource Stop = stop;

            public IBallGamePoints? Points;

            /// <summary>The sim tick a real player got the ball, for how long it can still keep it.</summary>
            public uint HeldSince;
            public bool HeldByPlayer;
        }

        [ConfigHelp<int>("Bots", "CatchDelay", ConfigScope.Arena, Default = DefaultCatchDelayMs, Min = 0, Max = 500,
            Description = "How long (ms) a bot's request for the ball takes to reach the server. Whoever's request arrives first has the " +
                "ball, and a player's arrives after their ping. With 0, bots win every scramble by having no ping. Learned ball " +
                "players were trained with delays of 0 to 100 ms.")]
        private uint ReadCatchDelay(Arena arena)
            => (uint)(Math.Clamp(_configManager.GetInt(arena.Cfg!, "Bots", "CatchDelay", DefaultCatchDelayMs), 0, 500) / MsPerSimTick);

        /// <summary>
        /// Makes sure the arena's ball game is kept for learned ball players. Returns why it cannot be, or null.
        /// </summary>
        private string? UseBallGame(ArenaData ad, Arena arena)
        {
            if (ad.BallGame is not null)
                return null;
            if (ad.Balls is null || !ad.Balls.TryGetBallSettings(arena, out BallSettings settings))
                return "this arena has no ball game";
            if (settings.Mode != SoccerMode.LeftRight)
                return "learned ball players know only the ball game with a goal on the left and one on the right (Soccer:Mode = 1)";

            ConfigHandle ch = arena.Cfg!;
            BallCourt court;
            try
            {
                court = new BallCourt(ad.World!.Canonical.Level, _configManager.GetInt(ch, "Soccer", "SpawnX", 512), _configManager.GetInt(ch, "Soccer", "SpawnY", 512));
            }
            catch (ArgumentException ex)
            {
                return $"they cannot play on this map: {ex.Message}";
            }

            CancellationTokenSource stop = new();
            ad.BallGame = new BallGame(new BallWatch(court)
            {
                GoalsToWin = Math.Max(1, Math.Abs(_configManager.GetInt(ch, "Soccer", "CapturePoints", 1))),
                WinBy = Math.Max(0, _configManager.GetInt(ch, "Soccer", "WinBy", 0)),
            }, stop)
            {
                Points = arena.GetInterface<IBallGamePoints>(),
            };
            UpdateBallBricks(ad);

            new Thread(() =>
            {
                long started = Environment.TickCount64;
                court.WarmUp(s_warmUpThreads, stop.Token);
                if (!stop.IsCancellationRequested)
                    _logManager.LogM(LogLevel.Info, nameof(BotsModule), $"The ways round the ball court of {arena.Name} took {(Environment.TickCount64 - started) / 1000} s to work out.");
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "ball court" }.Start();
            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena,
                $"Ball game for learned bots: {court.Places} places for a ship, first to {ad.BallGame.Watch.GoalsToWin} by {ad.BallGame.Watch.WinBy}; " +
                $"working out the ways round it ({court.WarmSize / 1_000_000} MB).");
            return null;
        }

        private static void StopBallGame(ArenaData ad, Arena arena)
        {
            if (ad.BallGame is not BallGame game)
                return;
            game.Stop.Cancel();
            if (game.Points is not null)
                arena.ReleaseInterface(ref game.Points);
            ad.BallGame = null;
        }

        /// <summary>The ball game for the bots to see this tick, or null while there is no ball in play. Called for every tick, as the ball
        /// changes hands between one and the next.</summary>
        private static BallWatch? SeeBallGame(ArenaData ad, ReplayController world)
        {
            if (ad.BallGame is not BallGame game)
                return null;
            WorldState w = world.Canonical;
            if ((uint)ad.SimBallSlot >= (uint)w.MaxBalls || !w.BallSlotInUse[ad.SimBallSlot])
                return null;

            BallWatch watch = game.Watch;
            watch.BallSlot = ad.SimBallSlot;
            watch.Carrier = w.TryGetBallCarrierSlot(ad.SimBallSlot, out int carrier) ? carrier : -1;

            // A real player's client keeps that player's carry time; here it can only be reckoned from when the server gave them the ball.
            watch.CarryTicksLeft = game.HeldByPlayer && watch.Carrier >= 0
                ? Math.Max(0, w.Ships[watch.Carrier].ShipSettings.SoccerThrowTime - (int)(world.CurrentTick - game.HeldSince)) : null;
            return watch;
        }

        /// <summary>Once a pump: the score, and who had the ball last, from the server's record of it.</summary>
        private void SyncBallGame(ArenaData ad, Arena arena, ReplayController world)
        {
            if (ad.BallGame is not BallGame game)
                return;
            if (game.Points is not null)
            {
                ReadOnlySpan<int> scores = game.Points.GetScores(arena);
                if (scores.Length >= 2)
                    (game.Watch.Score[0], game.Watch.Score[1]) = (scores[0], scores[1]);
            }

            BallRecord record = ad.LastBallRecord;
            game.Watch.LastHolder = record.CarrierId >= 0 && world.TryGetShipSlot(new QS.Networking.Protocols.Common.ID(record.CarrierId), out int holder) ? holder : -1;
            bool byPlayer = record.State == BallState.Carried && record.CarrierId >= 0 && FindBot(ad, record.CarrierId) is null;
            if (byPlayer && !game.HeldByPlayer)
                game.HeldSince = world.CurrentTick;
            game.HeldByPlayer = byPlayer;
        }

        // Bricks stop the ships of the teams that did not lay them. (The ball flies through them.)
        private static void UpdateBallBricks(ArenaData ad)
        {
            if (ad.BallGame is not BallGame game)
                return;
            for (int team = 0; team < 2; team++)
            {
                List<int> tiles = [];
                foreach ((BrickData brick, _) in ad.BallBricks)
                    if ((brick.Freq & 1) != team)
                        for (int y = Math.Min(brick.Y1, brick.Y2); y <= Math.Max(brick.Y1, brick.Y2); y++)
                            for (int x = Math.Min(brick.X1, brick.X2); x <= Math.Max(brick.X1, brick.X2); x++)
                                tiles.Add(y * 1024 + x);
                game.Watch.SetBricks(team, tiles);
            }
        }

        /// <summary>Lets go of bricks whose time is up.</summary>
        private static void DropOldBallBricks(ArenaData ad, uint tick)
        {
            if (ad.BallBricks.RemoveAll(b => (int)(tick - b.ExpireTick) > 0) > 0)
                UpdateBallBricks(ad);
        }

        // ---------------- Asking for the ball ----------------

        /// <summary>
        /// After every tick: each bot near enough to a loose ball asks for it, as its client would, and those whose request has had time to
        /// reach the server get it, in the order they arrive.
        /// </summary>
        /// <remarks>The sim has only the nearest ship ask, which may be a real player's, whose own client speaks for it. So the bots' requests
        /// are made here and not from the sim's event (<see cref="BallCatch"/>).</remarks>
        private void AskForBall(ArenaData ad, Arena arena, ReplayController world)
        {
            WorldState w = world.Canonical;
            if (ad.Balls is null || (uint)ad.SimBallSlot >= (uint)w.MaxBalls || !w.BallSlotInUse[ad.SimBallSlot] || ad.LastBallRecord.State != BallState.OnMap)
                return;

            uint now = world.CurrentTick;
            Bot? first = null;
            foreach (Bot bot in ad.Bots)
            {
                bool asked = bot.AskedRecord == ad.LastBallRecord && now - bot.AskedTick < BallCatch.AskAgainTicks;
                if (!asked)
                {
                    bot.CatchWaiting = false;
                    if (bot.Turret is not null || !BallCatch.CanAsk(w, ad.SimBallSlot, bot.ShipSlot))
                        continue;
                    BallCatch.Ask(w, bot.ShipSlot);
                    (bot.AskedRecord, bot.AskedTick, bot.CatchWaiting) = (ad.LastBallRecord, now, true);
                }
                // A bot that has died since it asked must not get the ball: it would hold it until it is back in play, at the other end of the
                // map. (A player's death reaches the server after the player's request, and has the ball dropped again at once.)
                if (bot.CatchWaiting && !w.IsShipPlaying(bot.ShipSlot))
                    bot.CatchWaiting = false;
                if (bot.CatchWaiting && now - bot.AskedTick >= ad.CatchDelayTicks && (first is null || (int)(bot.AskedTick - first.AskedTick) < 0))
                    first = bot;
            }
            if (first is null)
                return;

            first.CatchWaiting = false;
            // Somebody else's may have arrived since the sim was last told of the ball.
            if (!ad.Balls.TryGetBallData(arena, 0, out BallData server) || server.State != BallState.OnMap || server.Time != ad.LastBallRecord.Time)
                return;
            if (ad.Balls.TryPickupBall(arena, 0, first.Player))
            {
                first.CarryEndsTick = first.AskedTick + (uint)w.Ships[first.ShipSlot].ShipSettings.SoccerThrowTime;
                ReconcileBallToSim(ad, arena, world); // nobody else asks for it from the next tick on
            }
        }

        // A bot's carry time starts when it asks for the ball, which is written into the live world only (BallCatch.Ask): a rollback
        // that replays from before that forgets it, and the bot could keep the ball for ever. So it is put right at every pump.
        private static void KeepCarryTimes(ArenaData ad, ReplayController world)
        {
            foreach (Bot bot in ad.Bots)
            {
                ref ShipState ship = ref world.Canonical.Ships[bot.ShipSlot];
                if (!ship.IsCarryingBall || bot.CarryEndsTick == 0)
                    continue;
                int left = (int)(bot.CarryEndsTick - world.CurrentTick);
                if (Math.Abs(ship.BallCarryTimeLeft - left) > 2 && left <= ship.ShipSettings.SoccerThrowTime)
                    ship.BallCarryTimeLeft = Math.Max(1, left);
            }
        }

        // ---------------- Keys ----------------

        /// <summary>Presses a key that is no weapon's for a bot (<see cref="BotDecision.Key"/>).</summary>
        private static void PressKey(ReplayController world, Bot bot, ShipKey key, uint tick)
        {
            // With the ball every one of these keys throws it, and without it there is nothing to throw.
            if ((key == ShipKey.Throw) != world.Canonical.Ships[bot.ShipSlot].IsCarryingBall)
                return;
            world.EnqueueCommand(new PhysicsCommand
            {
                Tick = tick,
                Kind = key switch
                {
                    ShipKey.Throw or ShipKey.Portal => CommandKind.PortalPlace,
                    ShipKey.Warp => CommandKind.PortalWarp,
                    _ => CommandKind.RocketUse,
                },
                ShipSlot = bot.ShipSlot,
            });
        }
    }
}
