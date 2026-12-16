using System;
using QS.Networking.Protocols.Common;
using QS.Networking.Protocols.Game.Enums;
using QS.Physics.Legacy;
using SS.Core;
using SS.Core.ComponentCallbacks;
using SS.Packets.Game;
using SS.Utilities;

namespace SS.Bots
{
    // Greens (prizes). The sim lays them from the zone's green seed, as every Continuum client does, and picks one up when a bot flies
    // over it (applying the prize to the bot's ship). A bot's client would then tell the server, which tells everyone else: here that is
    // IGame.FakeGreen. Every pickup the server announces, a bot's or a player's, comes back into the sim as Continuum's S2C 0x08 does
    // to each client: the green at that tile goes, and teammates of the picker share the prize.
    public sealed partial class BotsModule
    {
        private const int MaxPendingGreens = 256;

        /// <summary>A pickup the server announced: who, where (tile), what, and when.</summary>
        private readonly record struct GreenInput(int PlayerId, short X, short Y, Prize Prize, ServerTick Time);

        // Any thread: queued for the pump.
        private void Callback_Green(Player player, int x, int y, Prize prize)
        {
            Arena? arena = player.Arena;
            if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
                return;

            ad.GreenInputs.Enqueue(new GreenInput(player.Id, (short)x, (short)y, prize, ServerTick.Now));
            while (ad.GreenInputs.Count > MaxPendingGreens && ad.GreenInputs.TryDequeue(out _)) { }
        }

        // Arena thread, in the pump: each announced pickup into the sim at the tick it happened (S2C 0x08, CommandKind.PlayerGotPrize).
        private static void DrainGreenInputs(ArenaData ad, ReplayController world, ServerTick now)
        {
            while (ad.GreenInputs.TryDequeue(out GreenInput green))
            {
                if (!world.TryGetShipSlot(new ID(green.PlayerId), out int slot))
                    continue; // a picker the sim has no ship for
                short prize = (short)green.Prize;
                world.EnqueueCommand(new PhysicsCommand
                {
                    Tick = SimTickOf(ad, world, now, green.Time),
                    Kind = CommandKind.PlayerGotPrize,
                    ShipSlot = slot,
                    PrizeType = (PrizeTypes)Math.Abs(prize),
                    PrizeNegative = prize < 0,
                    Position = new Point(green.X, green.Y), // the green's tile
                    WeaponLevel = unchecked((int)(uint)green.Time), // the packet's timestamp: a repeat changes nothing
                });
            }
        }

        // A bot flew over a green and the sim gave it the prize (PrizePickedUp): its client's C2S 0x07, made on the mainloop as players'
        // packets are. IntA = the prize type (0: a green with no prize, which Continuum does not report), IntB = 1 if negative,
        // IntC = the tile, (y << 10) | x (-1 off the map).
        private void ReportBotGreen(Bot bot, in EventSink.Entry e)
        {
            if (e.IntA == 0 || e.IntC < 0)
                return;
            short prize = (short)(e.IntB != 0 ? -e.IntA : e.IntA);
            _mainloop.QueueMainWorkItem(
                static work => work.Game.FakeGreen(work.Player, work.X, work.Y, (Prize)work.Prize),
                (Game: _game, Player: bot.Player, X: (short)(e.IntC & 0x3FF), Y: (short)(e.IntC >> 10), Prize: prize));
        }
    }
}
