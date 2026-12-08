namespace SS.Core.ComponentInterfaces
{
    /// <summary>
    /// What a turret is: where it stands, what it fires, how far, and how much damage it takes to destroy.
    /// </summary>
    public sealed record BotTurretOptions
    {
        /// <summary>Where it stands, in tiles (0-1023).</summary>
        public required short X { get; init; }

        /// <summary>Where it stands, in tiles (0-1023).</summary>
        public required short Y { get; init; }

        /// <summary>
        /// How much damage it takes to destroy it, in energy. Hits come off this instead of the turret's energy; its
        /// energy and recharge only decide when it can fire.
        /// </summary>
        public required int Damage { get; init; }

        /// <summary>Its team: it fires at ships on any other frequency. 0-9999.</summary>
        public short Freq { get; init; }

        /// <summary>Its ship. Speeds, fire delays, energy, recharge, turning and weapon levels come from this ship's settings.</summary>
        public ShipType Ship { get; init; } = ShipType.Warbird;

        /// <summary>Whether it fires its guns.</summary>
        public bool Bullets { get; init; } = true;

        /// <summary>Whether it fires its bombs.</summary>
        public bool Bombs { get; init; }

        /// <summary>How far it fires, in tiles: enemies further off are left alone.</summary>
        public int RangeTiles { get; init; } = 30;

        /// <summary>With both guns and bombs: guns at or within this many tiles, bombs beyond. 0 = half of <see cref="RangeTiles"/>.</summary>
        public int BombRangeTiles { get; init; }

        /// <summary>How many repels it is given; it repels fire on its way while it has any. 0 = none.</summary>
        public int Repels { get; init; }

        /// <summary>
        /// How well it aims: easy, medium or hard, or a profile the arena's config defines in a [BotProfile-&lt;name&gt;]
        /// section. Null = medium.
        /// </summary>
        public string? Profile { get; init; }

        /// <summary>Its name in the player list. Null or empty = "Turret".</summary>
        public string? Name { get; init; }
    }

    /// <summary>
    /// Server-side bot turrets: ships that stand at a fixed spot, turn to the nearest enemy within range and fire their guns
    /// and/or bombs at it. Unlike other ships they die only once they have taken the damage they were given — no hit lowers
    /// their energy. A destroyed turret is gone for good (<see cref="ComponentCallbacks.BotTurretDestroyedCallback"/>).
    /// Registered zone-wide by the Bots module (SS.Bots.BotsModule); turrets can only be put in arenas that attach it.
    /// Safe to call from any thread.
    /// </summary>
    public interface IBotTurrets : IComponentInterface
    {
        /// <summary>
        /// Puts a turret into <paramref name="arena"/>. It appears in the player list at once and starts firing on the
        /// arena's next bot tick.
        /// </summary>
        /// <returns>The turret's (fake) player, or null if it could not be made: the arena has no bots, the options are not
        /// valid (no damage, nothing to fire, a range below 1, a position off the map), or the player could not be created.
        /// If the bot simulation then has no room for it, it is removed again and a warning logged.</returns>
        Player? SpawnTurret(Arena arena, BotTurretOptions options);

        /// <summary>Removes a turret without it being destroyed (no death, no <see cref="ComponentCallbacks.BotTurretDestroyedCallback"/>).</summary>
        /// <returns>False if <paramref name="turret"/> is not a turret.</returns>
        bool RemoveTurret(Player turret);

        /// <summary>
        /// The damage a turret can still take before it is destroyed, in energy, as of the arena's last bot tick.
        /// </summary>
        /// <returns>False if <paramref name="turret"/> is not a turret.</returns>
        bool TryGetDamageLeft(Player turret, out int damageLeft);
    }
}
