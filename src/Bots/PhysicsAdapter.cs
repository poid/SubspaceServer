using QS.Networking.Protocols.Common; // ID
using QS.Networking.Protocols.Game;   // ShipTypes, WeaponTypes
using QS.Physics.Legacy;              // Point, PhysicsCommand, CommandKind
using QS.Physics.Legacy.Structs;      // ShipState
using SS.Core;                         // ShipType
using SS.Packets.Game;                 // C2S_PositionPacket, WeaponCodes, PlayerPositionStatus

namespace SS.Bots
{
    /// <summary>
    /// The single seam between the two worlds:
    /// <list type="bullet">
    ///   <item>Server side — <c>SS.Packets.Game</c>: pixel coordinates, <see cref="WeaponCodes"/>, <see cref="ShipType"/>.</item>
    ///   <item>Physics side — <c>QS</c>: 1000-scaled coordinates, <see cref="WeaponTypes"/>, <see cref="ShipTypes"/>.</item>
    /// </list>
    /// Every conversion between the two representations lives here so the units and enum
    /// mappings are defined in exactly one place.
    /// </summary>
    internal static class PhysicsAdapter
    {
        /// <summary>
        /// Wire coordinates are pixels; <see cref="ShipState.Coordinates1000"/> is pixels * 1000.
        /// Confirmed by the physics engine's own docs ("pixel coords (Coordinates1000 / 1000)").
        /// </summary>
        private const int CoordScale = 1000;

        // Wire XSpeed/YSpeed are the SAME unit as the engine's Velocity: 1:1, no scaling. Both are
        // Coordinates1000 per tick, i.e. the ship's "Speed" setting unit — the engine clamps a ship's
        // Velocity magnitude directly against TopSpeedCurrent (= the Speed setting), and Continuum's
        // max wire XSpeed is likewise the Speed setting. Confirmed against the physics engine's
        // ShipPositionUpdate velocity-clamp tests.
        private const int VelocityScale = 1;

        // The engine's weapon Direction is a 0..39999 ring (FullRotation1000 = 40000, i.e. 40 ship
        // rotations × 1000), 0 = up, increasing clockwise — the same orientation as the 40-position ship
        // rotation. So a ship rotation (0..39) maps to a fire direction by ×1000.
        private const int RotationToDirection = 1000;

        // Enum values are identical across the two type systems (verified): ShipType.Warbird(0)
        // .. Spec(8) == ShipTypes.WARBIRD(0) .. SPECTATOR(8); WeaponCodes == WeaponTypes for
        // Bullet(1)..Thor(8). A straight byte cast is therefore safe for the in-game ships/weapons.
        public static ShipTypes ToPhysicsShip(ShipType ship) => (ShipTypes)(byte)ship;
        public static WeaponTypes ToPhysicsWeapon(WeaponCodes code) => (WeaponTypes)(byte)code;

        // Continuum's toggle bits that the sim does not report (ShipState.ReportToggles leaves them to the host).
        private const byte FlashToggleBit = 0x10;
        private const byte IdleToggleBit = 0x80;

        /// <summary>
        /// Builds the outbound position packet for a simulated ship from what the sim says Continuum's client would
        /// have sent: the <c>Report*</c> snapshot the engine takes every tick after the ship's input (its keys), before
        /// the tick's packets and movement.
        /// </summary>
        /// <param name="s">The ship, as of the tick whose snapshot is sent (for a weapon packet, the tick of the shot).</param>
        /// <param name="weapon">True for a weapon packet: it carries <paramref name="weaponWord"/> and the ship's velocity.
        /// Any other packet carries the lead velocity (the velocity plus ten ticks of the tick's thrust), as Continuum's does.</param>
        /// <param name="weaponWord">The 16-bit weapon word the sim built for the shot (<c>EventKind.FireCommitted</c>).</param>
        /// <param name="flash">Set the flash bit: the first packet since the ship warped or uncloaked.</param>
        /// <param name="idle">Set bit 7: nothing about the ship's velocity or facing has changed since its last packet.</param>
        public static C2S_PositionPacket ToPositionPacket(in ShipState s, bool weapon, ushort weaponWord, bool flash, bool idle)
        {
            Point velocity = weapon ? s.ReportVelocity : s.ReportLeadVelocity;
            C2S_PositionPacket packet = new()
            {
                Rotation = (sbyte)(s.ReportDirection / RotationToDirection),
                X = (short)(s.ReportCoordinates1000.X / CoordScale),
                Y = (short)(s.ReportCoordinates1000.Y / CoordScale),
                XSpeed = (short)(velocity.X / VelocityScale),
                YSpeed = (short)(velocity.Y / VelocityScale),
                Bounty = unchecked((ushort)s.ReportBounty), // the low 16 bits, as Continuum sends it (a negative bounty included)
                Status = (PlayerPositionStatus)(s.ReportToggles | (flash ? FlashToggleBit : 0) | (idle ? IdleToggleBit : 0)),
                Energy = (short)Math.Clamp(s.ReportEnergy1000 / 1000, 0, short.MaxValue),
            };

            if (weapon)
                packet.Weapon = ToWeaponData(weaponWord);

            return packet;
        }

        /// <summary>
        /// The extra position data (energy, timer and item counts) for the same snapshot as
        /// <see cref="ToPositionPacket"/>, as Continuum's client builds it in the same call.
        /// </summary>
        public static ExtraPositionData ToExtraPositionData(in ShipState s)
        {
            uint items = s.ReportItems; // the ItemInfo word, already in the wire's layout
            return new ExtraPositionData
            {
                Energy = (ushort)Math.Clamp(s.ReportEnergy1000 / 1000, 0, ushort.MaxValue),
                Timer = (ushort)Math.Clamp(s.ReportTimer, 0, ushort.MaxValue),
                Shields = (items & 0x1) != 0,
                Super = (items & 0x2) != 0,
                Bursts = (byte)((items >> 2) & 0xF),
                Repels = (byte)((items >> 6) & 0xF),
                Thors = (byte)((items >> 10) & 0xF),
                Bricks = (byte)((items >> 14) & 0xF),
                Decoys = (byte)((items >> 18) & 0xF),
                Rockets = (byte)((items >> 22) & 0xF),
                Portals = (byte)((items >> 26) & 0xF),
            };
        }

        /// <summary>
        /// The 16-bit weapon word a position packet carries, as the sim reads it: type bits 0-4, level bits 5-6,
        /// bouncing shrapnel bit 7, shrapnel level bits 8-9, shrapnel count bits 10-14, alternate bit 15.
        /// </summary>
        public static ushort ToWeaponWord(in WeaponData weapon)
        {
            return (ushort)(
                ((byte)weapon.Type & 0x1F)
                | ((weapon.Level & 0x3) << 5)
                | (weapon.ShrapBouncing ? 0x80 : 0)
                | ((weapon.ShrapLevel & 0x3) << 8)
                | ((weapon.Shrap & 0x1F) << 10)
                | (weapon.Alternate ? 0x8000 : 0));
        }

        /// <summary>The reverse of <see cref="ToWeaponWord"/>.</summary>
        public static WeaponData ToWeaponData(ushort word)
        {
            return new WeaponData
            {
                Type = (WeaponCodes)(word & 0x1F),
                Level = (byte)((word >> 5) & 0x3),
                ShrapBouncing = (word & 0x80) != 0,
                ShrapLevel = (byte)((word >> 8) & 0x3),
                Shrap = (byte)((word >> 10) & 0x1F),
                Alternate = (word & 0x8000) != 0,
            };
        }

        /// <summary>Introduces a ship into the sim the first time it is seen (real player or bot).</summary>
        public static PhysicsCommand ShipAddCommand(int slot, uint tick, int externalId, ShipType ship, short freq, in C2S_PositionPacket pos)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipAddition,
                ShipSlot = slot,
                EntityId = new ID(externalId),
                ShipType = ToPhysicsShip(ship),
                Frequency = (ushort)freq,
                Rotation = (byte)pos.Rotation,
                Position = new Point(pos.X * CoordScale, pos.Y * CoordScale),
                Velocity = new Point(pos.XSpeed * VelocityScale, pos.YSpeed * VelocityScale),
            };
        }

        /// <summary>A real player's reported position, applied from every position packet it sends.</summary>
        public static PhysicsCommand ShipPositionCommand(int slot, uint tick, in C2S_PositionPacket pos)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipPositionUpdate,
                ShipSlot = slot,
                Rotation = (byte)pos.Rotation,
                Position = new Point(pos.X * CoordScale, pos.Y * CoordScale),
                Velocity = new Point(pos.XSpeed * VelocityScale, pos.YSpeed * VelocityScale),
            };
        }

        /// <summary>
        /// A real player's shot, relayed from the position packet that carried it. The sim fires it exactly as
        /// the packet describes — the packet's weapon word (type, level, shrapnel, alternate), from the packet's
        /// position, facing and velocity — with none of the fire key's checks: the player's own client already
        /// made those, and the server does not second-guess them.
        /// </summary>
        public static PhysicsCommand RemoteWeaponFireCommand(int slot, uint tick, in C2S_PositionPacket pos)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.RemoteWeaponFire,
                ShipSlot = slot,
                WeaponParameters = ToWeaponWord(in pos.Weapon),
                Position = new Point(pos.X * CoordScale, pos.Y * CoordScale),
                Direction = pos.Rotation * RotationToDirection,
                Velocity = new Point(pos.XSpeed * VelocityScale, pos.YSpeed * VelocityScale),
            };
        }

        /// <summary>
        /// A bot pressing its fire key. The sim runs the key as Continuum's client would — the fire delay, energy,
        /// safe-zone and other checks — and fires from the ship's own pose, with the level and shrapnel its upgrades
        /// give. If the shot goes out, the sim reports it with <c>EventKind.FireCommitted</c>.
        /// </summary>
        /// <param name="weapon">The weapon key; <see cref="WeaponTypes.Repel"/> is the repel key.</param>
        /// <param name="mine">With a bomb: lay it as a mine.</param>
        public static PhysicsCommand WeaponFireCommand(int slot, uint tick, WeaponTypes weapon, bool mine = false)
            => QS.Bots.BotKeys.Fire(slot, tick, weapon, mine);

        /// <summary>
        /// The server's verdict that a ship changed frequency (and, with <paramref name="toSpectator"/>, went to
        /// spectator). For a ship changing type as well, this goes first and <see cref="ShipTypeChangeCommand"/>
        /// second, on the same tick.
        /// </summary>
        /// <param name="otherPlayer">True for a real player: the sim then applies only what Continuum applies to
        /// ANOTHER player's ship (its weapons, frequency, flags and riders), since that player's own client does the
        /// rest and reports where its ship went. False for a bot, whose client the sim is.</param>
        public static PhysicsCommand ShipFrequencyChangeCommand(int slot, uint tick, short freq, bool otherPlayer, bool toSpectator)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipFrequencyChange,
                ShipSlot = slot,
                Frequency = (ushort)freq,
                WeaponAlternate = otherPlayer,
                ShipType = toSpectator ? ShipTypes.SPECTATOR : default,
            };
        }

        /// <summary>The server's verdict that a ship changed type. See <see cref="ShipFrequencyChangeCommand"/>.</summary>
        public static PhysicsCommand ShipTypeChangeCommand(int slot, uint tick, ShipType ship, bool otherPlayer)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipTypeChange,
                ShipSlot = slot,
                ShipType = ToPhysicsShip(ship),
                WeaponAlternate = otherPlayer,
            };
        }

        /// <summary>
        /// The toggles a real player's position packet reports (stealth, cloak, X-radar, antiwarp, flash, safety,
        /// UFO). The sim takes them as given, as Continuum does for another player.
        /// </summary>
        public static PhysicsCommand ShipToggleRelayCommand(int slot, uint tick, byte toggles)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipToggleRelay,
                ShipSlot = slot,
                WeaponLevel = toggles, // ShipToggleRelay reads the toggles byte from here
            };
        }

        /// <summary>A bot switching its multifire on or off.</summary>
        public static PhysicsCommand MultiFireCommand(int slot, uint tick, bool on)
            => QS.Bots.BotKeys.MultiFire(slot, tick, on);

        /// <summary>A bot switching its antiwarp on or off. Its next position packet carries the bit (ShipState.ReportToggles), which
        /// is what stops a player's client from warping near it.</summary>
        public static PhysicsCommand AntiWarpCommand(int slot, uint tick, bool on)
            => QS.Bots.BotKeys.AntiWarp(slot, tick, on);

        /// <summary>The bounty a real player's position packet reports, taken as given (the sim ignores a negative one).</summary>
        public static PhysicsCommand ShipBountyRelayCommand(int slot, uint tick, short bounty)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipBountyRelay,
                ShipSlot = slot,
                WeaponLevel = bounty, // ShipBountyRelay reads the bounty from here
            };
        }

        // Coordinates1000 per tile: 16 px/tile × 1000. Warp coordinates (0x32 / ?warpto) are TILE coords.
        private const int TileToCoord = 16 * CoordScale;

        /// <summary>
        /// The server's warp order (the <c>0x32</c> packet a real client acts on — <c>?warpto</c>), to a TILE
        /// coordinate. Used for a bot, whose client the sim is. The sim warps the ship as Continuum's client does: to
        /// that tile unless something blocks it there (then a random spot), stopped, with the warp flash.
        /// </summary>
        public static PhysicsCommand ShipWarpCommand(int slot, uint tick, short tileX, short tileY)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipWarpTo,
                ShipSlot = slot,
                Position = new Point(tileX, tileY), // ShipWarpTo reads tile coordinates, as on the wire
            };
        }

        /// <summary>
        /// The sim's external ID for one of the server's bricks. The server numbers bricks from 0, and 0 is the
        /// one ID the sim's slot allocator reserves for "no entity", so they are shifted up by one.
        /// </summary>
        public static int BrickExternalId(in BrickData brick) => (ushort)brick.BrickId + 1;

        /// <summary>
        /// Hands the sim a brick the server's brick module has already placed: its two tile corners, team and
        /// identity, existing from <paramref name="tick"/>. The sim does not second-guess it (no ship has to
        /// own a brick or be standing there). <paramref name="alreadyOld"/> is how many ticks of its life had
        /// gone by at <paramref name="tick"/> — non-zero only when the brick is older than the sim can rewind
        /// to — so that it still expires when the real one does.
        /// </summary>
        public static PhysicsCommand BrickAddCommand(int brickSlot, uint tick, in BrickData brick, int alreadyOld)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.BrickAdd,
                BrickSlot = brickSlot,
                EntityId = new ID(BrickExternalId(in brick)),
                BrickStart = new Point(brick.X1 * TileToCoord, brick.Y1 * TileToCoord),
                BrickEnd = new Point(brick.X2 * TileToCoord, brick.Y2 * TileToCoord),
                Frequency = (ushort)brick.Freq,
                WeaponLevel = alreadyOld, // BrickAdd reads the brick's age from here
            };
        }

        /// <summary>
        /// Tells the sim how many flags a ship is carrying. The server's flag game owns the flags; the sim only
        /// needs the count, for its flag-carrier rules (damage taken, weapon level, fire delay and cost).
        /// </summary>
        public static PhysicsCommand FlagCountCommand(int shipSlot, uint tick, int flagCount)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.SetFlagCount,
                ShipSlot = shipSlot,
                WeaponLevel = flagCount, // SetFlagCount reads the count from here
            };
        }

        /// <summary>
        /// Makes a ship a turret (CommandKind.SetTurret): hits come off <paramref name="damage"/> (whole energy) instead of
        /// its energy, and it dies once that is used up; pinned at <paramref name="pin1000"/> (Coordinates1000), nothing
        /// moves it.
        /// </summary>
        public static PhysicsCommand TurretCommand(int shipSlot, uint tick, int damage, bool pinned, Point pin1000)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.SetTurret,
                ShipSlot = shipSlot,
                WeaponLevel = damage,      // SetTurret reads the damage amount from here
                WeaponAlternate = pinned,  // …and whether it is pinned from here
                Position = pin1000,
            };
        }

        /// <summary>
        /// Gives a ship <paramref name="count"/> prizes of one type as the server's *prize does (S2C 0x20 —
        /// CommandKind.PrizeAward), or takes them away with <paramref name="negative"/>. Item counts stop at the ship's
        /// maximums.
        /// </summary>
        public static PhysicsCommand PrizeAwardCommand(int shipSlot, uint tick, QS.Networking.Protocols.Game.Enums.PrizeTypes prize, int count, bool negative)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.PrizeAward,
                ShipSlot = shipSlot,
                PrizeType = prize,
                PrizeNegative = negative,
                WeaponLevel = count, // PrizeAward reads the count from here
            };
        }

        /// <summary>Removes a ship from the sim.</summary>
        /// <param name="byServer">True when the server took the ship out — a real player leaving the arena or put
        /// in spectator. The sim then lets that tick's input run for the ship first, as Continuum handles the
        /// server's packet after the frame's input. False for a bot the module removes itself.</param>
        public static PhysicsCommand ShipRemoveCommand(int slot, uint tick, bool byServer = false)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.ShipRemoval,
                ShipSlot = slot,
                WeaponAlternate = byServer,
            };
        }

        /// <summary>Introduces a FREE (not-held) ball into the sim at a position. The slot must already be
        /// allocated via <see cref="ReplayController.GetOrAllocateBallSlot"/>.</summary>
        public static PhysicsCommand BallAddCommand(int ballSlot, uint tick, int ballExternalId, Point position1000, Point velocity, short freq)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.BallAdd,
                BallSlot = ballSlot,
                EntityId = new ID(ballExternalId),
                Position = position1000,
                Velocity = velocity,
                Frequency = (ushort)freq,
            };
        }

        /// <summary>
        /// Throws the ball a ship is carrying. The sim throws it as Continuum does: from the ship's position, along
        /// its facing, at the ship's velocity plus the <c>Soccer:BallSpeed</c> setting — so aim by facing the ship
        /// first. The sim reports the throw with <c>EventKind.BallFired</c>.
        /// </summary>
        public static PhysicsCommand BallFireCommand(int shipSlot, int ballSlot, uint tick)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.BallFire,
                ShipSlot = shipSlot,
                BallSlot = ballSlot,
            };
        }

        /// <summary>Removes a ball from the sim (e.g. to reset it after a goal).</summary>
        public static PhysicsCommand BallRemoveCommand(int ballSlot, uint tick)
        {
            return new PhysicsCommand
            {
                Tick = tick,
                Kind = CommandKind.BallRemoval,
                BallSlot = ballSlot,
            };
        }
    }
}
