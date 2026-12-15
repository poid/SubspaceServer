using System;
using System.Collections.Generic;
using SS.Core;
using SS.Core.ComponentInterfaces;

namespace SS.Bots
{
    // ?listbots (and ?spawnbot list): what bots an arena has, for anyone to see.
    public sealed partial class BotsModule
    {
        /// <summary>Past this many bots, ?listbots gives the counts only, unless asked for all.</summary>
        private const int ListBotsMostLines = 30;

        [CommandHelp(
            Targets = CommandTarget.None,
            Args = "[all]",
            Description = """
                Lists the server-side bots in your arena: how many of each kind, then one line each with its freq,
                ship, kind (combat, ball, learned, learned ball, turret, orbit or straight), the network a learned bot
                is flown by, its profile (easy, medium, hard, ultra, or one the arena defines, such as league) and
                where it came from (count: the arena keeps it; ?spawnbot; ?spawnturret; placement; load test).
                Past 30 bots it gives the counts only; all lists every one. ?spawnbot list does the same.
                """)]
        private void Command_listbots(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
            => ListBots(player, parameters);

        private void ListBots(Player player, ReadOnlySpan<char> parameters)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            if (!ad.Attached)
            {
                _chat.SendMessage(player, "Bots: there are no bots in this arena.");
                return;
            }

            bool all = parameters.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

            // The bot list is the arena thread's; read it there.
            Player caller = player;
            if (!_arenaLoop.QueueArenaWorkItem(arena, _ => SendBotList(arena, ad, caller, all), arena))
                _chat.SendMessage(player, "Bots: could not read the bot list on the arena's thread.");
        }

        // Must run on the arena's thread.
        private void SendBotList(Arena arena, ArenaData ad, Player player, bool all)
        {
            List<Bot> bots = ad.Bots;
            if (bots.Count == 0)
            {
                _chat.SendMessage(player, $"Bots: there are no bots in {arena.Name}.");
                return;
            }

            // How many of each kind, network and profile, most first; and the reasons standing bots are not the learned ones
            // the arena asked for, each once.
            List<(BotLabel Label, int Count)> kinds = [];
            List<string> notes = [];
            foreach (Bot bot in bots)
            {
                BotLabel label = bot.Label;
                int i = 0;
                while (i < kinds.Count
                    && !(kinds[i].Label.Kind == label.Kind && kinds[i].Label.Model == label.Model && kinds[i].Label.Profile == label.Profile))
                {
                    i++;
                }

                if (i < kinds.Count)
                    kinds[i] = (kinds[i].Label, kinds[i].Count + 1);
                else
                    kinds.Add((label, 1));

                if (label.Note is string note && !notes.Contains(note))
                    notes.Add(note);
            }
            kinds.Sort((a, b) => b.Count.CompareTo(a.Count));

            _chat.SendMessage(player, $"Bots in {arena.Name}: {bots.Count}");
            foreach ((BotLabel label, int count) in kinds)
            {
                _chat.SendMessage(player,
                    $"  {count,3} {label.Kind}{(label.Model is not null || label.Profile is not null ? " (" : "")}{label.Model}{(label.Model is not null && label.Profile is not null ? ", " : "")}{label.Profile}{(label.Model is not null || label.Profile is not null ? ")" : "")}");
            }
            foreach (string note in notes)
                _chat.SendMessage(player, $"  Not learned: {note}.");

            if (bots.Count > ListBotsMostLines && !all)
            {
                _chat.SendMessage(player, $"  ?listbots all lists each of the {bots.Count}.");
                return;
            }

            // One line each, by freq.
            List<Bot> sorted = new(bots);
            sorted.Sort(static (a, b) => a.Player.Freq != b.Player.Freq
                ? a.Player.Freq.CompareTo(b.Player.Freq)
                : string.Compare(a.Player.Name, b.Player.Name, StringComparison.OrdinalIgnoreCase));

            _chat.SendMessage(player, $"  {"Name",-20} {"Freq",4} {"Ship",-9} {"Kind",-12} {"Network",-10} {"Profile",-10} From");
            foreach (Bot bot in sorted)
            {
                BotLabel label = bot.Label;
                _chat.SendMessage(player,
                    $"  {bot.Player.Name,-20} {bot.Player.Freq,4} {bot.Player.Ship,-9} {label.Kind,-12} {label.Model ?? "-",-10} {label.Profile ?? "-",-10} {label.Origin}{(label.Note is not null ? " (not learned)" : "")}");
            }
        }
    }
}
