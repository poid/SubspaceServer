using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using QS.Networking.Protocols.Common; // ID
using QS.Physics.Legacy;              // ReplayController
using QS.Bots;                        // IBotBrain
using QS.Bots.Ai;                     // BotProfile
using QS.Bots.Brains;                 // CombatBrain, BallBrain
using SS.Core;
using SS.Core.ComponentAdvisors;      // IPlayerPositionAdvisor
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;

namespace SS.Bots
{
    // The arena's standing bots: a number of bots the module keeps in the arena by itself ([Bots] Count and the
    // settings beside it), making room for real players as they join and coming back as they leave.
    //
    // Everything here is decided on the arena's thread, once a second (MaintainBotCount, from the pump). Only making
    // the fake players is done on the mainloop, as for every other bot: the pump asks for them (BotCountRequest), the
    // mainloop makes them, and hands them back to the arena's thread to be put in the sim. One request is out at a time.
    public sealed partial class BotsModule
    {
        /// <summary>Ticks (10 ms) between checks of an arena's bot count.</summary>
        private const int CountCheckTicks = 100;

        /// <summary>Ticks to wait before trying to add bots again after the sim could not take them.</summary>
        private const int CountRetryTicks = 3000;

        /// <summary>The most standing bots an arena may ask for.</summary>
        private const int MaxBotCount = 100;

        /// <summary>The most freqs the standing bots may be spread over.</summary>
        private const int MaxCountFreqs = 32;

        /// <summary>The most bots added in one check, so a large count arrives over a few seconds rather than at once.</summary>
        private const int MaxCountSpawns = 8;

        private static readonly char[] ListSeparators = [',', ' ', '\t'];

        /// <summary>An arena's bot count settings. Never changed once made: a config change makes a new one.</summary>
        private sealed class BotCountConfig
        {
            public required int Count;
            public required short[] Freqs;
            public required BotProfile[] Profiles;

            /// <summary>Empty for learned ball players that are not told: theirs goes by their team (BallShip).</summary>
            public required ShipType[] Ships;
            public required bool Ball;

            /// <summary>The network that flies them, for learned bots; null for the others.</summary>
            public required LearnedModels.Model? Model;
            public required bool MakeRoom;
            public required bool WhenEmpty;

            /// <summary>The settings that decide what each bot is (freqs, profiles, ships, brain), as one string. A bot
            /// made under another roster is replaced.</summary>
            public required string Roster;
        }

        /// <summary>What a standing bot is, and its place among the others on its freq.</summary>
        /// <param name="Freq">The freq it was made for (staff may have moved it since).</param>
        /// <param name="Index">Its place on that freq, from 0: decides its profile and ship.</param>
        /// <param name="Number">Its number in the arena, from 1: its name.</param>
        /// <param name="Model">The network that flies it, for a learned bot.</param>
        private sealed record StandingBot(string Roster, short Freq, int Index, int Number, BotProfile Profile, ShipType Ship, bool Ball, LearnedModels.Model? Model);

        /// <summary>Standing bots on their way: asked for by the pump, made on the mainloop.</summary>
        private sealed record BotCountRequest(Arena Arena, List<StandingBot> Bots);

        [ConfigHelp<int>("Bots", "Count", ConfigScope.Arena, Default = 0, Min = 0, Max = MaxBotCount,
            Description = "How many bots the arena keeps by itself. They are added while someone is in the arena (see " +
                "Bots:WhenEmpty), make room for real players (see Bots:MakeRoom), and are replaced if they are removed. " +
                "Bots from ?spawnbot and turrets are extra. Changes apply at once. ?botcount changes it until the arena " +
                "is restarted. Needs SS.Bots.BotsModule attached to the arena.")]
        [ConfigHelp("Bots", "Freqs", ConfigScope.Arena, Default = "0,1",
            Description = "The freqs the arena's standing bots (Bots:Count) are shared evenly over, as a comma-separated " +
                "list. Bots on different freqs fight each other. In an arena with TeamVersus matches, use public play " +
                "freqs (0 to 9).")]
        [ConfigHelp("Bots", "Profiles", ConfigScope.Arena, Default = "medium",
            Description = "The profiles of the standing bots (Bots:Count), as a comma-separated list: easy, medium, hard, " +
                "ultra, or the names of [BotProfile-<name>] sections. The bots of each freq take them in turn, so every freq " +
                "gets the same mix.")]
        [ConfigHelp("Bots", "Ships", ConfigScope.Arena, Default = "warbird",
            Description = "The ships of the standing bots (Bots:Count), as a comma-separated list of ship names (or their " +
                "first three letters or more). The bots of each freq take them in turn. Not needed for a learned ball player, " +
                "which takes the Warbird on even freqs and the Javelin on odd ones.")]
        [ConfigHelp("Bots", "Brain", ConfigScope.Arena, Default = "combat",
            Description = "What the standing bots (Bots:Count) do. combat: fight the other freqs. ball: play the ball game. " +
                "learned: flown by a trained network (Bots:Model), which fights the other freqs or plays the ball game.")]
        [ConfigHelp("Bots", "Model", ConfigScope.Arena,
            Description = "The trained network that flies the standing bots with Bots:Brain = learned: a file in conf/bots, " +
                "without its .qsbot extension. Not needed if there is only one. Of the profile, learned bots use the reaction " +
                "delay and the aim error. A network flies only the ship, and only under the ship and weapon settings, it was " +
                "trained with; otherwise the bots are scripted ones, and the log says why. Of the profile, learned ball players use " +
                "the reaction delay, ThrowTiles, ThrowBounces and ThrowPixelsOff. Files are read when an arena starts.")]
        [ConfigHelp<bool>("Bots", "MakeRoom", ConfigScope.Arena, Default = true,
            Description = "Whether each real player in a ship takes the place of one standing bot (Bots:Count), one from " +
                "the player's own freq if there is one. Players the bots cannot see (those in a match, where public " +
                "play is kept apart) do not count. 0 = the bots stay whoever plays.")]
        [ConfigHelp<bool>("Bots", "WhenEmpty", ConfigScope.Arena, Default = false,
            Description = "Whether the standing bots (Bots:Count) stay while no real player is in the arena (spectators " +
                "count as being in it). 0 saves the CPU time of bots playing with nobody watching.")]
        private BotCountConfig ReadBotCount(Arena arena)
        {
            ConfigHandle ch = arena.Cfg!;

            int count = Math.Clamp(_configManager.GetInt(ch, "Bots", "Count", 0), 0, MaxBotCount);

            List<short> freqs = [];
            foreach (string item in ReadList(ch, "Freqs"))
            {
                if (!short.TryParse(item, out short freq) || freq < 0 || freq > 9999 || freq == arena.SpecFreq)
                    WarnSetting(arena, "Freqs", item, "a freq from 0 to 9999 (and not the spectator freq)");
                else if (freqs.Count < MaxCountFreqs && !freqs.Contains(freq))
                    freqs.Add(freq);
            }
            if (freqs.Count == 0)
                freqs.AddRange([0, 1]);

            List<BotProfile> profiles = [];
            foreach (string item in ReadList(ch, "Profiles"))
            {
                BotProfile profile = ProfileNamed(arena, item, out bool known);
                if (known)
                    profiles.Add(profile);
                else
                    WarnSetting(arena, "Profiles", item, $"easy, medium, hard, ultra or a [BotProfile-{item}] section");
            }
            if (profiles.Count == 0)
                profiles.Add(ProfileNamed(arena, null, out _)); // the arena's medium

            List<ShipType> ships = [];
            foreach (string item in ReadList(ch, "Ships"))
            {
                if (TryParseShip(item, out ShipType ship))
                    ships.Add(ship);
                else
                    WarnSetting(arena, "Ships", item, "a ship");
            }

            bool ball = false;
            LearnedModels.Model? model = null;
            string? brain = _configManager.GetStr(ch, "Bots", "Brain")?.Trim();
            if (!string.IsNullOrEmpty(brain))
            {
                ball = brain.Equals("ball", StringComparison.OrdinalIgnoreCase);
                if (brain.Equals("learned", StringComparison.OrdinalIgnoreCase))
                {
                    string name = _configManager.GetStr(ch, "Bots", "Model")?.Trim() ?? "";
                    if (_models.TryGet(name, out LearnedModels.Model found))
                        model = found;
                    else
                        WarnSetting(arena, "Model", name, $"a model in conf/bots (there are: {_models.Names})");
                }
                else if (!ball && !brain.Equals("combat", StringComparison.OrdinalIgnoreCase))
                    WarnSetting(arena, "Brain", brain, "combat, ball or learned");
            }
            if (ships.Count == 0 && model is not { PlaysBall: true }) // a learned ball player's ship goes by its team
                ships.Add(ShipType.Warbird);

            return new BotCountConfig
            {
                Count = count,
                Freqs = [.. freqs],
                Profiles = [.. profiles],
                Ships = [.. ships],
                Ball = ball,
                Model = model,
                MakeRoom =_configManager.GetBool(ch, "Bots", "MakeRoom", true),
                WhenEmpty = _configManager.GetBool(ch, "Bots", "WhenEmpty", false),
                Roster = $"{string.Join(',', freqs)}|{string.Join(',', profiles.ConvertAll(p => p.Name))}|{string.Join(',', ships)}|{ball}|{model?.Name} {model?.Written.Ticks}",
            };
        }

        private string[] ReadList(ConfigHandle ch, string key)
            => _configManager.GetStr(ch, "Bots", key)?.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries) ?? [];

        private void WarnSetting(Arena arena, string key, string value, string wanted)
            => _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, $"Bots:{key}: '{value}' is not {wanted}; ignored.");

        // The arena's config changed: take the new Bots:Diagnostics, and the new count settings on the arena's thread. A
        // count set by ?botcount stands unless the count in the config is what changed.
        private void Callback_ArenaAction(Arena arena, ArenaAction action)
        {
            if (action != ArenaAction.ConfChanged || !arena.TryGetExtraData(_adKey, out ArenaData? ad) || !ad.Attached)
                return;

            ad.Diagnostics = ReadDiagnostics(arena);

            BotCountConfig config = ReadBotCount(arena);
            _arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                if (!ad.Attached)
                    return;

                if (ad.CountConfig is not null && ad.CountConfig.Count != config.Count)
                    ad.CountOverride = -1;
                ad.CountConfig = config;
            }, arena);
        }

        /// <summary>
        /// Brings the arena's standing bots to the number its settings ask for. Arena thread (the pump); does its
        /// work once every <see cref="CountCheckTicks"/>.
        /// </summary>
        private void MaintainBotCount(ArenaData ad, Arena arena)
        {
            ServerTick now = ServerTick.Now;
            if (now - ad.LastCountCheck < CountCheckTicks || arena.Status != ArenaState.Running)
                return;
            ad.LastCountCheck = now;

            DropGoneBots(ad);

            if (ad.CountConfig is not BotCountConfig config || ad.CountRequest is not null)
                return; // nothing set up, or bots are on their way: wait for them before counting again

            int count = ad.CountOverride >= 0 ? ad.CountOverride : config.Count;
            int standing = CountStanding(ad);
            if (count == 0 && standing == 0)
                return;

            // How many bots each freq should have now.
            short[] freqs = config.Freqs;
            Span<int> players = stackalloc int[freqs.Length];
            Span<int> target = stackalloc int[freqs.Length];
            CountPlayers(ad, arena, freqs, players, out int playing, out bool anyone);
            if (!anyone && !config.WhenEmpty)
                count = 0;
            ShareBots(count, players, config.MakeRoom ? playing : 0, target);

            // Bots the settings have since made something else of go; their replacements are added below.
            int removed = 0;
            for (int i = ad.Bots.Count - 1; i >= 0; i--)
            {
                if (ad.Bots[i].Standing is StandingBot s && s.Roster != config.Roster)
                {
                    RemoveBot(ad, ad.Bots[i], endFake: true);
                    removed++;
                }
            }

            List<StandingBot>? wanted = null;
            for (int f = 0; f < freqs.Length; f++)
            {
                int have = 0;
                foreach (Bot bot in ad.Bots)
                    if (bot.Standing is StandingBot s && s.Freq == freqs[f])
                        have++;

                for (; have > target[f]; have--)
                {
                    RemoveBot(ad, BotToRemove(ad, freqs[f]), endFake: true);
                    removed++;
                }

                // The lowest places on the freq that no bot has.
                for (int place = 0; have < target[f] && (wanted?.Count ?? 0) < MaxCountSpawns; place++)
                {
                    if (HasPlace(ad, freqs[f], place))
                        continue;

                    (wanted ??= []).Add(new StandingBot(config.Roster, freqs[f], place, place * freqs.Length + f + 1,
                        config.Profiles[place % config.Profiles.Length],
                        config.Ships.Length > 0 ? config.Ships[place % config.Ships.Length] : BallShip(freqs[f]), config.Ball, config.Model));
                    have++;
                }
            }

            if (removed > 0)
                _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, $"Bot count: removed {removed} ({CountStanding(ad)} left, {playing} player(s) in ships).");

            if (wanted is null || (ad.CountHoldTicks > 0 && now - ad.CountHoldSince < ad.CountHoldTicks))
                return;

            // Built before any player is made, so an arena whose sim cannot be built does not flash bots in and out.
            EnsureWorld(arena, ad);
            if (ad.World is null)
            {
                HoldBotCount(ad, now);
                return;
            }

            BotCountRequest request = new(arena, wanted);
            ad.CountRequest = request;
            _mainloop.QueueMainWorkItem(MainloopWork_MakeStandingBots, request);
        }

        private static void HoldBotCount(ArenaData ad, ServerTick now)
        {
            ad.CountHoldSince = now;
            ad.CountHoldTicks = CountRetryTicks;
        }

        private static int CountStanding(ArenaData ad)
        {
            int standing = 0;
            foreach (Bot bot in ad.Bots)
                if (bot.Standing is not null)
                    standing++;
            return standing;
        }

        private static bool HasPlace(ArenaData ad, short freq, int place)
        {
            foreach (Bot bot in ad.Bots)
                if (bot.Standing is StandingBot s && s.Freq == freq && s.Index == place)
                    return true;
            return false;
        }

        // Which of a freq's standing bots goes first: one that is dead, so nobody sees a ship vanish; else the newest.
        // The freq has at least one.
        private static Bot BotToRemove(ArenaData ad, short freq)
        {
            Bot? pick = null;
            foreach (Bot bot in ad.Bots)
            {
                if (bot.Standing is StandingBot s && s.Freq == freq && (pick is null || bot.IsDead || !pick.IsDead))
                    pick = bot;
            }
            return pick!;
        }

        /// <summary>
        /// Shares a number of bots evenly over freqs, then takes one away for each player: from the player's own freq
        /// while it has bots, else from the freq with the most.
        /// </summary>
        /// <param name="count">The bots to share out.</param>
        /// <param name="players">The players on each of the freqs.</param>
        /// <param name="making">How many players to make room for, those on other freqs included (0 = none).</param>
        /// <param name="target">Receives the bots each freq should have.</param>
        private static void ShareBots(int count, ReadOnlySpan<int> players, int making, Span<int> target)
        {
            for (int i = 0; i < target.Length; i++)
                target[i] = count / target.Length + (i < count % target.Length ? 1 : 0);

            for (int i = 0; i < target.Length && making > 0; i++)
            {
                int own = Math.Min(Math.Min(players[i], target[i]), making);
                target[i] -= own;
                making -= own;
            }

            for (; making > 0; making--)
            {
                int most = 0;
                for (int i = 1; i < target.Length; i++)
                    if (target[i] >= target[most])
                        most = i;
                if (target[most] == 0)
                    return;
                target[most]--;
            }
        }

        // The real players in the arena: whether there are any, how many are in ships among the bots, and how many of
        // those are on each of the bots' freqs.
        private void CountPlayers(ArenaData ad, Arena arena, ReadOnlySpan<short> freqs, Span<int> onFreq, out int playing, out bool anyone)
        {
            onFreq.Clear();
            playing = 0;
            anyone = false;

            ImmutableArray<IPlayerPositionAdvisor> advisors = arena.GetAdvisors<IPlayerPositionAdvisor>();

            _playerData.Lock();
            try
            {
                foreach (Player player in _playerData.Players)
                {
                    if (player.Arena != arena || player.Status != PlayerState.Playing || !player.IsHuman)
                        continue;

                    anyone = true;
                    if (player.Ship == ShipType.Spec || !PlaysAmongBots(ad, advisors, player, freqs))
                        continue;

                    playing++;
                    int f = freqs.IndexOf(player.Freq);
                    if (f >= 0)
                        onFreq[f]++;
                }
            }
            finally
            {
                _playerData.Unlock();
            }

            // Forget those who have left.
            if (ad.SeenByBots.Count > 0)
            {
                foreach (int id in ad.SeenByBots.Keys)
                    if (_playerData.PidToPlayer(id) is not Player player || player.Arena != arena)
                        ad.SeenByBots.Remove(id);
            }
        }

        // Whether a player in a ship plays among the bots, as against in a match that is kept apart from them
        // (IsHiddenFrom). Only a bot can tell, so the answer is kept for while there is none: joining or leaving a match
        // changes the player's freq, so it holds as long as the freq does. A player no bot has seen counts only on one of
        // the bots' own freqs; at worst that brings in a bot, which then sees the player and settles it.
        private static bool PlaysAmongBots(ArenaData ad, ImmutableArray<IPlayerPositionAdvisor> advisors, Player player, ReadOnlySpan<short> freqs)
        {
            if (advisors.IsDefaultOrEmpty)
                return true;

            if (ad.Bots.Count > 0)
            {
                bool seen = !IsHiddenFrom(advisors, player, ad.Bots[0].Player, new C2S_PositionPacket { X = 1, Y = 1 });
                ad.SeenByBots[player.Id] = (player.Freq, seen);
                return seen;
            }

            if (ad.SeenByBots.TryGetValue(player.Id, out (short Freq, bool Seen) last) && last.Freq == player.Freq)
                return last.Seen;

            return freqs.Contains(player.Freq);
        }

        /// <summary>
        /// Whether the arena's advisors keep a player's positions from another, as the Game module would find when
        /// sending this one on: the match modules do, between a match and everyone outside it. The caller holds the
        /// player data lock, as the Game module does.
        /// </summary>
        private static bool IsHiddenFrom(ImmutableArray<IPlayerPositionAdvisor> advisors, Player player, Player viewer, C2S_PositionPacket position)
        {
            ExtraPositionData extra = default;
            int extraLength = 0;
            foreach (IPlayerPositionAdvisor advisor in advisors)
            {
                advisor.EditIndividualPositionPacket(player, viewer, ref position, ref extra, ref extraLength);
                if (position.X < 0 || position.Y < 0)
                    return true;
            }
            return false;
        }

        // Takes out the bots whose fake player was ended by something other than this module (?killfake), which tells
        // nobody: the ship would go on flying in the sim, and count as a bot. Arena thread.
        private void DropGoneBots(ArenaData ad)
        {
            for (int i = ad.Bots.Count - 1; i >= 0; i--)
            {
                Bot bot = ad.Bots[i];
                if (!ReferenceEquals(_playerData.PidToPlayer(bot.Player.Id), bot.Player))
                    RemoveBot(ad, bot, endFake: false);
            }
        }

        // Makes the fake players of the standing bots the pump asked for, then hands them to the arena's thread.
        private void MainloopWork_MakeStandingBots(BotCountRequest request)
        {
            Arena arena = request.Arena;
            if (!arena.TryGetExtraData(_adKey, out ArenaData? ad) || !ad.Attached || ad.CountRequest != request)
                return; // detached or called off (?killbots) since

            List<(Player Player, StandingBot Standing)> made = new(request.Bots.Count);
            foreach (StandingBot standing in request.Bots)
            {
                // As ?spawnbot: made in spectator mode, then put in its ship, which is what makes clients draw it.
                if (_fake.CreateFakePlayer($"Bot {standing.Number}", arena, ShipType.Spec, standing.Freq) is not Player player)
                    continue;

                _game.SetShipAndFreq(player, standing.Ship, standing.Freq);
                made.Add((player, standing));
            }

            if (!_arenaLoop.QueueArenaWorkItem(arena, _ => AddStandingBots(ad, arena, request, made), arena))
            {
                foreach ((Player player, _) in made)
                    _fake.EndFaked(player);
                ad.CountRequest = null;
            }
        }

        // Puts the standing bots just made into the sim. Arena thread.
        private void AddStandingBots(ArenaData ad, Arena arena, BotCountRequest request, List<(Player Player, StandingBot Standing)> made)
        {
            if (ad.CountRequest != request || ad.World is not ReplayController world)
            {
                foreach ((Player player, _) in made)
                    _fake.EndFaked(player);
                return;
            }

            ad.CountRequest = null;
            ad.CountHoldTicks = 0;

            int added = 0;
            foreach ((Player player, StandingBot standing) in made)
            {
                int slot = world.GetOrAllocateShipSlot(new ID(player.Id));
                if (slot <= 0)
                {
                    _fake.EndFaked(player);
                    if (ad.CountHoldTicks == 0)
                    {
                        HoldBotCount(ad, ServerTick.Now);
                        _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, "Bot count: the simulation has no ship slot left.");
                    }
                    continue;
                }

                // Added, and warped at once to where the arena spawns the freq's players (tile 0,0 = the spawn the
                // arena's settings give, as when it respawns after a death).
                uint tick = world.CurrentTick + 1;
                C2S_PositionPacket spawn = new() { X = 512 * 16, Y = 512 * 16 };
                world.EnqueueCommand(PhysicsAdapter.ShipAddCommand(slot, tick, player.Id, standing.Ship, standing.Freq, in spawn));
                world.EnqueueCommand(PhysicsAdapter.ShipWarpCommand(slot, tick, 0, 0));

                IBotBrain brain;
                BotLabel label;
                string profileName = standing.Profile.Name;
                if (standing.Ball)
                {
                    brain = new BallBrain(standing.Profile);
                    label = new("ball", null, profileName, "count");
                }
                else if (standing.Model is LearnedModels.Model model)
                {
                    if (WhyNotLearned(ad, arena, model, standing.Ship) is string whyNot)
                    {
                        brain = model.PlaysBall ? new BallBrain(standing.Profile) : new CombatBrain(standing.Profile);
                        label = new(model.PlaysBall ? "ball" : "combat", null, profileName, "count", whyNot);
                        _logManager.LogA(LogLevel.Warn, nameof(BotsModule), arena, $"Bot count: bot {standing.Number} is a scripted bot, not a learned one: {whyNot}.");
                    }
                    else
                    {
                        brain = NewLearnedBrain(model, standing.Profile);
                        label = new(model.PlaysBall ? "learned ball" : "learned", model.Name, profileName, "count");
                    }
                }
                else
                {
                    brain = new CombatBrain(standing.Profile);
                    label = new("combat", null, profileName, "count");
                }
                ad.AddedShipIds.Add(player.Id);
                ad.PlayerById[player.Id] = player;
                ad.Bots.Add(new Bot
                {
                    Player = player,
                    ShipSlot = slot,
                    Brain = brain,
                    Label = label,
                    SimShip = standing.Ship,
                    SimFreq = standing.Freq,
                    Standing = standing,
                });
                added++;
            }

            System.Threading.Volatile.Write(ref ad.RosterChanged, 1);
            int learned = 0;
            foreach (Bot bot in ad.Bots)
                if (bot.Standing is not null && bot.Brain is LearnedBrain or LearnedBallBrain)
                    learned++;
            _logManager.LogA(LogLevel.Info, nameof(BotsModule), arena, $"Bot count: added {added} ({CountStanding(ad)} now, {learned} learned).");
        }

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "[<count> | reset]",
            Description = """
                Shows or sets how many bots this arena keeps by itself (the arena's Bots:Count setting). They make
                room for real players unless Bots:MakeRoom is 0. A count you set lasts until the arena restarts or
                its config's count changes; reset goes back to the config's. The bots' freqs, profiles and ships
                come from the arena's [Bots] settings. For bots besides these, see ?spawnbot.
                """)]
        private void Command_botcount(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (!ad.Attached)
            {
                _chat.SendMessage(player, "Bots: this arena has no bots. Add SS.Bots.BotsModule to its Modules:AttachModules.");
                return;
            }

            parameters = parameters.Trim();
            bool set = !parameters.IsEmpty;
            int count = -1; // the config's
            if (set && !parameters.Equals("reset", StringComparison.OrdinalIgnoreCase)
                && (!int.TryParse(parameters, out count) || count < 0 || count > MaxBotCount))
            {
                _chat.SendMessage(player, $"Bots: usage is ?botcount [<0 to {MaxBotCount}> | reset].");
                return;
            }

            // The count is the arena thread's; change and read it there.
            if (!_arenaLoop.QueueArenaWorkItem(arena, _ =>
            {
                if (ad.CountConfig is not BotCountConfig config)
                    return;

                if (set)
                {
                    ad.CountOverride = count;
                    ad.CountHoldTicks = 0;
                }

                int now = ad.CountOverride >= 0 ? ad.CountOverride : config.Count;
                _chat.SendMessage(player, $"Bots: this arena keeps {now} bot(s){(config.MakeRoom && now > 0 ? ", less one for each player in a ship" : "")}" +
                    $"{(ad.CountOverride >= 0 ? $" (set by ?botcount; its config says {config.Count})" : "")}. There are {CountStanding(ad)} now.");
            }, arena))
            {
                _chat.SendMessage(player, "Bots: could not reach the arena's thread.");
            }
        }
    }
}
