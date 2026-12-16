using System;
using System.Collections.Generic;
using System.Text;
using QS.Bots;
using QS.Networking.Protocols.Common;
using QS.Networking.Protocols.Game;
using QS.Physics.Legacy;
using QS.Physics.Legacy.Structs;
using SS.Core;
using SS.Core.ComponentInterfaces;

namespace SS.Bots
{
    // Bots' keys that need the server (bricks), and ?botkey, which has a bot press any key once so each can be seen working.
    public sealed partial class BotsModule
    {
        /// <summary>The keys ?botkey can press.</summary>
        private enum TestKey : byte { Bullet, Spread, Bomb, Mine, Thor, Burst, Decoy, Repel, Rocket, Portal, Warp, Brick }

        /// <summary>A key ?botkey asked a bot to press: who asked, and the bot as it was when the key went in.</summary>
        private sealed class PendingTestKey
        {
            public required Player Caller;
            public required TestKey Key;
            public uint Tick;          // the sim tick the key runs on; 0 until it is pressed
            public ShipState Before;   // the ship just before that tick
        }

        [CommandHelp(
            Targets = CommandTarget.None | CommandTarget.Player,
            Args = "[<bot name>] bullet|spread|bomb|mine|thor|burst|decoy|repel|rocket|portal|warp|brick",
            Description = """
                Has a bot in your arena press one key once, then says what came of it: the weapon that went out, the
                portal laid, where a warp took it, the brick asked for, or why nothing happened (none left, not enough
                energy, its weapons not ready). Name the bot, or send the command to it privately.
                spread: one shot with multifire on. mine: the bomb key, laying a mine. warp: to its portal, or without
                one (at full energy) somewhere at random.
                """)]
        private void Command_botkey(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad) || !ad.Attached)
            {
                _chat.SendMessage(player, "Bots: there are no bots in this arena.");
                return;
            }

            // The key is the last word; the bot is the private target, or the words before the key.
            ReadOnlySpan<char> text = parameters.Trim();
            int split = text.LastIndexOf(' ');
            ReadOnlySpan<char> keyWord = split < 0 ? text : text[(split + 1)..];
            string name = split < 0 ? "" : text[..split].Trim().ToString();
            if (!Enum.TryParse(keyWord, ignoreCase: true, out TestKey key) || int.TryParse(keyWord, out _))
            {
                _chat.SendMessage(player, "Usage: ?botkey <bot name> bullet|spread|bomb|mine|thor|burst|decoy|repel|rocket|portal|warp|brick");
                return;
            }
            if (target.TryGetPlayerTarget(out Player? targeted))
                name = targeted.Name ?? "";
            if (name.Length == 0)
            {
                _chat.SendMessage(player, "Bots: name the bot, or send ?botkey to it privately.");
                return;
            }

            Player caller = player;
            if (!_arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                Bot? bot = null;
                foreach (Bot b in ad.Bots)
                    if (string.Equals(b.Player.Name, name, StringComparison.OrdinalIgnoreCase))
                        bot = b;
                if (bot is null || ad.World is not ReplayController world)
                {
                    _chat.SendMessage(caller, $"Bots: there is no bot called {name} here.");
                    return;
                }

                ref readonly ShipState ship = ref world.Canonical.Ships[bot.ShipSlot];
                if (ship.DeathRemainingTimer > 0 || ship.EnterDelayRemaining > 0)
                {
                    _chat.SendMessage(caller, $"Bots: {bot.Player.Name} is dead; try again once it is back.");
                    return;
                }
                if (ship.IsCarryingBall)
                {
                    _chat.SendMessage(caller, $"Bots: {bot.Player.Name} holds the ball, and most keys would throw it; try once it has let go.");
                    return;
                }

                bot.TestKey = new PendingTestKey { Caller = caller, Key = key };
            }, arena))
            {
                _chat.SendMessage(player, "Bots: could not queue the key on the arena's thread.");
            }
        }

        /// <summary>Presses a key ?botkey asked for, in the pump, on the tick <paramref name="tick"/>. Arena thread.</summary>
        private static void PressTestKey(ReplayController world, Bot bot, uint tick)
        {
            PendingTestKey test = bot.TestKey!;
            ref readonly ShipState ship = ref world.Canonical.Ships[bot.ShipSlot];
            test.Before = ship;
            test.Tick = tick;

            int slot = bot.ShipSlot;
            switch (test.Key)
            {
                case TestKey.Bullet:
                    // One shot with multifire off, then back as it was.
                    world.EnqueueCommand(BotKeys.MultiFire(slot, tick, on: false));
                    world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Bullet));
                    if (ship.MultiFireEnabled)
                        world.EnqueueCommand(BotKeys.MultiFire(slot, tick + 1, on: true));
                    break;
                case TestKey.Bomb: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Bomb)); break;
                case TestKey.Mine: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Bomb, mine: true)); break;
                case TestKey.Thor: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Thor)); break;
                case TestKey.Burst: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Burst)); break;
                case TestKey.Decoy: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Decoy)); break;
                case TestKey.Repel: world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Repel)); break;
                case TestKey.Spread:
                    // Multifire for this one shot, then back as it was (a brain that says how it wants it says so again anyway;
                    // a ship without multifire fires one bullet).
                    world.EnqueueCommand(BotKeys.MultiFire(slot, tick, on: true));
                    world.EnqueueCommand(BotKeys.Fire(slot, tick, WeaponTypes.Bullet));
                    if (!ship.MultiFireEnabled)
                        world.EnqueueCommand(BotKeys.MultiFire(slot, tick + 1, on: false));
                    break;
                default:
                    ShipKey shipKey = test.Key switch
                    {
                        TestKey.Rocket => ShipKey.Rocket,
                        TestKey.Portal => ShipKey.Portal,
                        TestKey.Warp => ShipKey.Warp,
                        _ => ShipKey.Brick,
                    };
                    if (BotKeys.TryPress(slot, tick, shipKey, ship.IsCarryingBall, out PhysicsCommand command))
                        world.EnqueueCommand(command);
                    break;
            }
        }

        /// <summary>
        /// Tells whoever used ?botkey what came of the key, once its tick has run: the tick's events for the bot, and what it
        /// spent. Arena thread, in the pump, right after the tick.
        /// </summary>
        private void ReportTestKeys(ArenaData ad, ReplayController world, int firstEvent)
        {
            foreach (Bot bot in ad.Bots)
            {
                if (bot.TestKey is not PendingTestKey test || test.Tick == 0 || world.CurrentTick < test.Tick)
                    continue;
                bot.TestKey = null;

                ref readonly ShipState now = ref world.Canonical.Ships[bot.ShipSlot];
                ref readonly ShipState before = ref test.Before;
                StringBuilder sb = new();
                List<EventSink.Entry>? events = ad.EventCollector?.Events;
                for (int i = firstEvent; events is not null && i < events.Count; i++)
                {
                    EventSink.Entry e = events[i];
                    if (e.PrimaryId.Int != bot.Player.Id)
                        continue;
                    string? what = e.Kind switch
                    {
                        EventKind.FireCommitted => DescribeWeaponWord(e.IntA),
                        EventKind.PortalPlaced => $"laid a portal at {e.IntA},{e.IntB}",
                        EventKind.WarpFlash => $"warped to {now.Coordinates1000.X / 16000},{now.Coordinates1000.Y / 16000}",
                        EventKind.BrickDropRequested => $"asked for a brick at {e.IntA},{e.IntB}",
                        _ => null,
                    };
                    if (what is null)
                        continue;
                    sb.Append(sb.Length == 0 ? "" : "; ").Append(what);
                }
                if (test.Key == TestKey.Rocket && now.RocketTimeRemaining > 0 && now.RocketsCurrent < before.RocketsCurrent)
                    sb.Append(sb.Length == 0 ? "" : "; ").Append("rocket burning");

                (string item, int had, int has) = test.Key switch
                {
                    TestKey.Thor => ("thors", before.ThorsCurrent, now.ThorsCurrent),
                    TestKey.Burst => ("bursts", before.BurstsCurrent, now.BurstsCurrent),
                    TestKey.Decoy => ("decoys", before.DecoysCurrent, now.DecoysCurrent),
                    TestKey.Repel => ("repels", before.RepelsCurrent, now.RepelsCurrent),
                    TestKey.Rocket => ("rockets", before.RocketsCurrent, now.RocketsCurrent),
                    TestKey.Portal => ("portals", before.PortalsCurrent, now.PortalsCurrent),
                    TestKey.Brick => ("bricks", before.BricksCurrent, now.BricksCurrent),
                    _ => ("energy", before.Energy1000 / 1000, now.Energy1000 / 1000),
                };
                string key = test.Key.ToString().ToLowerInvariant();
                string outcome = sb.Length > 0
                    ? sb.ToString()
                    : $"nothing happened (its weapons ready {(before.NextWeaponFireTick <= test.Tick ? "yes" : $"in {before.NextWeaponFireTick - test.Tick} ticks")}, energy {before.Energy1000 / 1000}/{before.EnergyMax}{(before.InSafeZone ? ", in a safe zone" : "")})";
                _chat.SendMessage(test.Caller, $"Bots: {bot.Player.Name} pressed {key}: {outcome}. {item} {had} -> {has}.");
            }
        }

        private static string DescribeWeaponWord(int word)
        {
            WeaponTypes type = (WeaponTypes)(word & 0x1F);
            int level = (word >> 5) & 3;
            bool flag = (word & 0x8000) != 0;
            return type switch
            {
                WeaponTypes.Bullet or WeaponTypes.BouncingBullet => $"fired a level {level + 1} {(type == WeaponTypes.Bullet ? "bullet" : "bouncing bullet")}{(flag ? " (multifire)" : "")}",
                WeaponTypes.Bomb or WeaponTypes.ProximityBomb => $"{(flag ? "laid" : "fired")} a level {level + 1} {(type == WeaponTypes.Bomb ? "" : "prox ")}{(flag ? "mine" : "bomb")}",
                WeaponTypes.Thor => "fired a thor",
                WeaponTypes.Burst => "fired a burst",
                WeaponTypes.Decoy => "laid a decoy",
                WeaponTypes.Repel => "repelled",
                _ => $"fired weapon {type}",
            };
        }

        // ---------------- Bricks ----------------

        /// <summary>
        /// A bot's brick key went through in the sim (BrickDropRequested: one brick and the fire delay spent), which is a client's
        /// C2S 0x1C. The server lays the brick as it does for a player — the arena's brick mode works out where from the bot's
        /// position and facing — and sends it to everyone; it comes back to the sim like any other brick (Callback_BricksPlaced).
        /// Made on the mainloop, where players' brick requests are handled.
        /// </summary>
        private void LayBotBrick(Arena arena, Bot bot, int tileX, int tileY)
        {
            _mainloop.QueueMainWorkItem(
                static work =>
                {
                    (BotsModule module, Arena arena, Player player, short x, short y) = work;
                    if (player.Arena != arena || player.Status != PlayerState.Playing || player.Ship == ShipType.Spec)
                        return;

                    IBrickHandler? handler = arena.GetInterface<IBrickHandler>();
                    IBrickManager? manager = arena.GetInterface<IBrickManager>();
                    try
                    {
                        if (handler is null || manager is null)
                        {
                            module._logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, $"{player.Name} asked for a brick, but the arena lays none (no brick module).");
                            return;
                        }

                        List<BrickLocation> bricks = new();
                        handler.HandleBrick(player, x, y, bricks);
                        foreach (BrickLocation b in bricks)
                            manager.DropBrick(arena, player.Freq, b.X1, b.Y1, b.X2, b.Y2);
                    }
                    finally
                    {
                        if (handler is not null)
                            arena.ReleaseInterface(ref handler);
                        if (manager is not null)
                            arena.ReleaseInterface(ref manager);
                    }
                },
                (this, arena, bot.Player, (short)tileX, (short)tileY));
        }
    }
}
