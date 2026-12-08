namespace SS.Core.ComponentCallbacks
{
    /// <summary>
    /// Fired when a bot turret (<see cref="ComponentInterfaces.IBotTurrets"/>) has taken all the damage it was given and
    /// died. Its death has already been processed as any player's (<see cref="KillCallback"/> fired before this); the
    /// turret is removed from the arena once its explosion has played. Fired on the arena's thread.
    /// </summary>
    [CallbackHelper]
    public static partial class BotTurretDestroyedCallback
    {
        /// <param name="arena">The arena the turret was in.</param>
        /// <param name="turret">The turret's (fake) player. Still in the arena when this fires.</param>
        /// <param name="killer">The player whose hit used up the last of its damage; null if nobody caused it, or the
        /// player has since left.</param>
        public delegate void BotTurretDestroyedDelegate(Arena arena, Player turret, Player? killer);
    }
}
