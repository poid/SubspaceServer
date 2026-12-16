using System;
using System.Globalization;
using QS.Bots.Ai;                  // BotProfile
using SS.Core;                     // ConfigHandle
using SS.Core.ComponentInterfaces; // IConfigManager

namespace SS.Bots
{
    /// <summary>
    /// Bot profiles from an arena's configuration: the built-in easy / medium / hard / ultra, each with any settings the arena
    /// changes, and profiles of the arena's own, named in a <c>[BotProfile-&lt;name&gt;]</c> section.
    /// </summary>
    /// <remarks>
    /// <para>A section <c>[BotProfile-medium]</c> changes the built-in medium profile; any other name needs a <c>Base</c>
    /// key (easy, medium, hard or ultra: the profile it starts from), which is also what makes the name a profile. Every
    /// other key is optional: a key left out keeps the base profile's value, so a section lists only what it
    /// changes. Shares and multipliers are in percent.</para>
    /// <code>
    /// [BotProfile-league]
    /// Base = hard
    /// PreferredRange = 28
    /// EngageRange = 40
    /// BackOffStart = 60
    /// FinishTargetEnergy = 30
    /// JukeTicks = 40
    /// </code>
    /// <list type="table">
    ///   <item><term>Aggression, Caution</term><description>% (100 = the usual weight) on attacking / defensive actions.</description></item>
    ///   <item><term>AimError</term><description>Max random aim error, ring positions (40 to a full turn).</description></item>
    ///   <item><term>ReactionHeartbeats</term><description>Heartbeats between decisions.</description></item>
    ///   <item><term>ReactionTicks</term><description>How old, in ticks, the target state the bot aims at is.</description></item>
    ///   <item><term>ShotMargin</term><description>Pixels outside the target's hit box a shot may pass and still be fired, at full energy.</description></item>
    ///   <item><term>DodgeDamage</term><description>Incoming damage worth dodging, % of maximum energy.</description></item>
    ///   <item><term>Radar</term><description>Tiles within which enemies are seen (0 = whole arena).</description></item>
    ///   <item><term>DecisionNoise</term><description>% of random noise on each action's score.</description></item>
    ///   <item><term>ValueShots</term><description>1 = hold shots not worth their energy.</description></item>
    ///   <item><term>LowEnergyCostWeight</term><description>% extra weight on a shot's energy as energy runs low (with ValueShots).</description></item>
    ///   <item><term>FreeShotEnergy</term><description>Energy %, at or above which shots count as free: no ValueShots or MinHitChance hold, and a bomb goes out where the guns' line misses, whatever it costs; below it MinHitChance applies in step with the energy spent (0 = never free).</description></item>
    ///   <item><term>FireReserve</term><description>Energy % a shot may not take the bot below, except a bomb that finishes the target (0 = off).</description></item>
    ///   <item><term>MinHitChance</term><description>Least % chance a shot must have of connecting by the time it arrives, the target dodging; all of it at empty energy with FreeShotEnergy, half against a target being finished (0 = off).</description></item>
    ///   <item><term>RetreatEnergy</term><description>Energy % below which the bot backs off to RetreatRange until back to ReturnEnergy (0 = off).</description></item>
    ///   <item><term>ReturnEnergy</term><description>Energy % at which a retreat ends (default 60).</description></item>
    ///   <item><term>RetreatRange</term><description>Tiles held while retreating (default 60).</description></item>
    ///   <item><term>PreferredRange</term><description>Tiles held from the enemy fought.</description></item>
    ///   <item><term>EngageRange</term><description>Tiles within which the bot fights rather than closes in.</description></item>
    ///   <item><term>HitChanceReaction</term><description>Ticks a target is assumed to take to start dodging, in the bot's hit chances (default: fitted to league recordings per weapon).</description></item>
    ///   <item><term>BackOffStart</term><description>Energy % below which the held range grows in step (0 = off).</description></item>
    ///   <item><term>BackOffRangeScale</term><description>% of the preferred range held at empty energy (with BackOffStart).</description></item>
    ///   <item><term>LowEnergyBackOff</term><description>Energy % below which the range is half again (without BackOffStart; 0 = off).</description></item>
    ///   <item><term>LowEnergyBackOffUnthreatened</term><description>That %, while the target does not threaten the bot.</description></item>
    ///   <item><term>FinishTargetEnergy</term><description>Target energy % below which (and below the bot's own) the bot closes in to finish, its MinHitChance halved (0 = off).</description></item>
    ///   <item><term>FinishRange</term><description>Tiles closed to when finishing.</description></item>
    ///   <item><term>JukeTicks</term><description>Ticks per juke stretch (0 = off).</description></item>
    ///   <item><term>JukeOffset</term><description>Ring positions off the aim while juking (10 = square to the enemy).</description></item>
    ///   <item><term>FocusFire</term><description>% nearer an enemy a teammate is attacking counts when choosing a target, at most 90 (0 = off: always the nearest enemy).</description></item>
    ///   <item><term>TeamRange</term><description>Tiles: with no teammate this close, a combat bot rejoins one instead of chasing or retreating alone, unless that means flying past its enemy (0 = off).</description></item>
    ///   <item><term>OutnumberedBy</term><description>With TeamRange: also break off a fight when outnumbered by this many within engage range (0 = off).</description></item>
    ///   <item><term>TeammateBlastLimit</term><description>Hold a bomb whose blast would take at least this % of a teammate's energy (0 = off).</description></item>
    ///   <item><term>CoverRange</term><description>Tiles: turn on an enemy attacking a teammate this near who is below CoverEnergy, rather than on the nearest enemy (0 = off).</description></item>
    ///   <item><term>CoverEnergy</term><description>With CoverRange: energy % below which a teammate under attack is helped (default 40).</description></item>
    ///   <item><term>StaggerRetreat</term><description>% lower RetreatEnergy counts while at least half the teammates around are lower on energy and recharging, so the team does not all retreat at once (0 = off).</description></item>
    ///   <item><term>SeesTrueEnergy</term><description>1 = goes by its enemy's true energy, which no player can see, instead of an estimate from the shots and hits seen (as ultra does).</description></item>
    ///   <item><term>MultiFire</term><description>1 = a scripted bot always fires its guns with multifire, 0 = never (default: whichever gains more at its range).</description></item>
    ///   <item><term>ThrowBounces</term><description>The most bounces off walls a learned ball player foresees in a throw (easy 0, medium 1, hard 2, ultra any).</description></item>
    ///   <item><term>ThrowPixelsOff</term><description>How many pixels off, at most, a learned ball player judges its throws, 0 to 30 (easy 8, medium 6, hard 4, ultra 0).</description></item>
    ///   <item><term>ThrowTiles</term><description>From how far a learned ball player shoots at the goal, in tiles the ball flies (easy 30, medium 35, hard 40, ultra any). People score from 11 to 21 mostly.</description></item>
    ///   <item><term>UseItems</term><description>1 = a scripted bot uses all its items, 0 = none (hard and ultra 1, easy and medium 0). The keys below change one item each.</description></item>
    ///   <item><term>UseBursts</term><description>1 = fires a burst near walls, when its pellets would hit the enemy after their first bounce for enough damage.</description></item>
    ///   <item><term>BurstEnergy</term><description>% of the enemy's energy a burst must be expected to take, when it would not kill (default 50).</description></item>
    ///   <item><term>UseThors</term><description>1 = fires a thor when a wall stops its guns, or when it cannot afford a shot but the thor would kill.</description></item>
    ///   <item><term>UseMines</term><description>1 = lays a mine behind itself when an enemy follows close, at 60% energy or more.</description></item>
    ///   <item><term>UseDecoys</term><description>1 = lays a decoy when an enemy near aims at it or has fire on its way, while low or chased.</description></item>
    ///   <item><term>UseRockets</term><description>1 = rockets to reach a far fight, and away from a chaser when low.</description></item>
    ///   <item><term>RocketStream</term><description>1 = with UseRockets, also rockets into an enemy ahead to put a stream of bullets on it (default 0: it lost fights against bots).</description></item>
    ///   <item><term>UsePortals</term><description>1 = lays portals: a safe point at full energy with no enemy near, and when chased, to come back to behind the chaser.</description></item>
    ///   <item><term>UseWarps</term><description>1 = warps to its portal away from fire that would kill it or behind its chaser, and without one, at full energy, when stuck.</description></item>
    ///   <item><term>UseBricks</term><description>1 = bricks a passage behind itself when chased through it.</description></item>
    ///   <item><term>UseAntiWarp</term><description>1 = switches antiwarp on while an enemy is in its reach, so it cannot warp or portal away; off otherwise. Learned bots too; not in ball games.</description></item>
    ///   <item><term>GreenRange</term><description>Tiles within which a scripted bot goes for a green when it has nothing to fight (hard and ultra 15, easy and medium 0 = never).</description></item>
    ///   <item><term>FollowsDecoys</term><description>1 = an enemy's decoy can fool the bot (all built-in profiles but ultra).</description></item>
    ///   <item><term>DecoyFooled</term><description>% chance that a decoy fools it, decided per decoy (default 50). A fooled bot goes after the decoy until the enemy fires and the decoy does not, or one of its shots passes through it.</description></item>
    /// </list>
    /// </remarks>
    internal static class BotProfileConfig
    {
        private const string SectionPrefix = "BotProfile-";

        /// <summary>
        /// The profile <paramref name="name"/> names in the arena's configuration <paramref name="ch"/>: a built-in one
        /// with the arena's changes, or one of the arena's own. False if the name is neither.
        /// </summary>
        public static bool TryGet(IConfigManager config, ConfigHandle ch, ReadOnlySpan<char> name, out BotProfile profile)
        {
            profile = BotProfile.Medium;
            if (name.IsEmpty)
                return false;

            string section = string.Concat(SectionPrefix, name);
            BotProfile? builtIn = BuiltIn(name);
            BotProfile? baseProfile = builtIn;
            if (config.GetStr(ch, section, "Base") is string baseName)
                baseProfile = BuiltIn(baseName.AsSpan().Trim()) ?? BotProfile.Medium;
            if (baseProfile is null)
                return false; // not built in, and the arena has no such profile

            BotProfile p = baseProfile with { Name = builtIn is not null ? builtIn.Name : name.ToString().ToLowerInvariant() };

            if (Percent(config, ch, section, "Aggression") is float aggression) p = p with { Aggression = aggression };
            if (Percent(config, ch, section, "Caution") is float caution) p = p with { Caution = caution };
            if (Int(config, ch, section, "AimError") is int aimError) p = p with { AimErrorPositions = Math.Max(0, aimError) };
            if (Int(config, ch, section, "ReactionHeartbeats") is int beats) p = p with { ReactionHeartbeats = Math.Max(1, beats) };
            if (Int(config, ch, section, "ReactionTicks") is int reaction) p = p with { ReactionTicks = Math.Max(0, reaction) };
            if (Int(config, ch, section, "ShotMargin") is int margin) p = p with { ShotMarginMaxPx = Math.Max(0, margin) };
            if (Percent(config, ch, section, "DodgeDamage") is float dodge) p = p with { DodgeDamageFraction = dodge };
            if (Int(config, ch, section, "Radar") is int radar) p = p with { AwarenessRange1000 = Math.Max(0, radar) * 16L * 1000 };
            if (Percent(config, ch, section, "DecisionNoise") is float noise) p = p with { DecisionNoise = noise };
            if (Int(config, ch, section, "ValueShots") is int valueShots) p = p with { ValueShots = valueShots != 0 };
            if (Percent(config, ch, section, "LowEnergyCostWeight") is float costWeight) p = p with { LowEnergyCostWeight = costWeight };
            if (Percent(config, ch, section, "FreeShotEnergy") is float free) p = p with { FreeShotEnergyShare = free };
            if (Percent(config, ch, section, "FireReserve") is float reserve) p = p with { FireReserveShare = Math.Clamp(reserve, 0f, 1f) };
            if (Percent(config, ch, section, "MinHitChance") is float minChance) p = p with { MinHitChance = Math.Clamp(minChance, 0f, 1f) };
            if (Percent(config, ch, section, "RetreatEnergy") is float retreat) p = p with { RetreatEnergyShare = Math.Clamp(retreat, 0f, 1f) };
            if (Percent(config, ch, section, "ReturnEnergy") is float returnAt) p = p with { ReturnEnergyShare = Math.Clamp(returnAt, 0f, 1f) };
            if (Int(config, ch, section, "RetreatRange") is int retreatRange) p = p with { RetreatRangeTiles = Math.Max(1, retreatRange) };
            if (Int(config, ch, section, "PreferredRange") is int range) p = p with { PreferredRangeTiles = Math.Max(1, range) };
            if (Int(config, ch, section, "EngageRange") is int engage) p = p with { EngageRangeTiles = Math.Max(1, engage) };
            if (Int(config, ch, section, "HitChanceReaction") is int hitReaction) p = p with { HitChanceReactionTicks = Math.Max(0, hitReaction) };
            if (Percent(config, ch, section, "BackOffStart") is float backOffStart) p = p with { BackOffStartShare = backOffStart };
            if (Percent(config, ch, section, "BackOffRangeScale") is float backOffScale) p = p with { BackOffRangeScale = Math.Max(1f, backOffScale) };
            if (Percent(config, ch, section, "LowEnergyBackOff") is float lowBackOff) p = p with { LowEnergyBackOff = lowBackOff };
            if (Percent(config, ch, section, "LowEnergyBackOffUnthreatened") is float calm) p = p with { LowEnergyBackOffUnthreatened = calm };
            if (Percent(config, ch, section, "FinishTargetEnergy") is float finish) p = p with { FinishTargetEnergyShare = finish };
            if (Int(config, ch, section, "FinishRange") is int finishRange) p = p with { FinishRangeTiles = Math.Max(1, finishRange) };
            if (Int(config, ch, section, "JukeTicks") is int jukeTicks) p = p with { JukeTicks = Math.Max(0, jukeTicks) };
            if (Int(config, ch, section, "JukeOffset") is int jukeOffset) p = p with { JukeOffset = Math.Clamp(jukeOffset, -20, 20) };
            if (Percent(config, ch, section, "FocusFire") is float focusFire) p = p with { FocusFireShare = Math.Clamp(focusFire, 0f, 0.9f) };
            if (Int(config, ch, section, "TeamRange") is int teamRange) p = p with { TeamRangeTiles = Math.Max(0, teamRange) };
            if (Int(config, ch, section, "OutnumberedBy") is int outnumberedBy) p = p with { OutnumberedBy = Math.Max(0, outnumberedBy) };
            if (Percent(config, ch, section, "TeammateBlastLimit") is float blastLimit) p = p with { TeammateBlastLimit = blastLimit };
            if (Int(config, ch, section, "CoverRange") is int coverRange) p = p with { CoverRangeTiles = Math.Max(0, coverRange) };
            if (Percent(config, ch, section, "CoverEnergy") is float coverEnergy) p = p with { CoverEnergyShare = Math.Clamp(coverEnergy, 0f, 1f) };
            if (Percent(config, ch, section, "StaggerRetreat") is float stagger) p = p with { StaggerRetreatShare = Math.Clamp(stagger, 0f, 1f) };
            if (Int(config, ch, section, "SeesTrueEnergy") is int seesEnergy) p = p with { SeesTrueEnergy = seesEnergy != 0 };
            if (Int(config, ch, section, "MultiFire") is int multiFire) p = p with { MultiFire = multiFire != 0 };
            if (Int(config, ch, section, "ThrowBounces") is int throwBounces) p = p with { ThrowBounces = Math.Max(0, throwBounces) };
            if (Int(config, ch, section, "ThrowPixelsOff") is int throwOff) p = p with { ThrowPixelsOff = Math.Clamp(throwOff, 0, 30) };
            if (Int(config, ch, section, "ThrowTiles") is int throwTiles) p = p with { ThrowTiles = Math.Max(0, throwTiles) };
            // UseItems sets every item at once; a key for one item, read after it, changes that one.
            if (Int(config, ch, section, "UseItems") is int items)
                p = p with
                {
                    UseBursts = items != 0, UseThors = items != 0, UseMines = items != 0, UseDecoys = items != 0,
                    UseRockets = items != 0, UsePortals = items != 0, UseWarps = items != 0, UseBricks = items != 0,
                    UseAntiWarp = items != 0,
                };
            if (Int(config, ch, section, "UseBursts") is int bursts) p = p with { UseBursts = bursts != 0 };
            if (Percent(config, ch, section, "BurstEnergy") is float burstEnergy) p = p with { BurstEnergyShare = Math.Clamp(burstEnergy, 0f, 1f) };
            if (Int(config, ch, section, "UseThors") is int thors) p = p with { UseThors = thors != 0 };
            if (Int(config, ch, section, "UseMines") is int mines) p = p with { UseMines = mines != 0 };
            if (Int(config, ch, section, "UseDecoys") is int decoys) p = p with { UseDecoys = decoys != 0 };
            if (Int(config, ch, section, "UseRockets") is int rockets) p = p with { UseRockets = rockets != 0 };
            if (Int(config, ch, section, "RocketStream") is int stream) p = p with { RocketStream = stream != 0 };
            if (Int(config, ch, section, "UsePortals") is int portals) p = p with { UsePortals = portals != 0 };
            if (Int(config, ch, section, "UseWarps") is int warps) p = p with { UseWarps = warps != 0 };
            if (Int(config, ch, section, "UseBricks") is int bricks) p = p with { UseBricks = bricks != 0 };
            if (Int(config, ch, section, "UseAntiWarp") is int antiWarp) p = p with { UseAntiWarp = antiWarp != 0 };
            if (Int(config, ch, section, "GreenRange") is int greenRange) p = p with { GreenRangeTiles = Math.Max(0, greenRange) };
            if (Int(config, ch, section, "FollowsDecoys") is int followsDecoys) p = p with { FollowsDecoys = followsDecoys != 0 };
            if (Percent(config, ch, section, "DecoyFooled") is float fooled) p = p with { DecoyFooledChance = Math.Clamp(fooled, 0f, 1f) };

            profile = p;
            return true;
        }

        private static BotProfile? BuiltIn(ReadOnlySpan<char> name)
        {
            if (name.Equals("easy", StringComparison.OrdinalIgnoreCase)) return BotProfile.Easy;
            if (name.Equals("medium", StringComparison.OrdinalIgnoreCase)) return BotProfile.Medium;
            if (name.Equals("hard", StringComparison.OrdinalIgnoreCase)) return BotProfile.Hard;
            if (name.Equals("ultra", StringComparison.OrdinalIgnoreCase)) return BotProfile.Ultra;
            return null;
        }

        // The key's whole-number value, or null when it is not set (or not a number).
        private static int? Int(IConfigManager config, ConfigHandle ch, string section, string key)
            => config.GetStr(ch, section, key) is string s
               && int.TryParse(s.AsSpan().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

        // The key's value in percent as a fraction (60 → 0.6), or null when it is not set.
        private static float? Percent(IConfigManager config, ConfigHandle ch, string section, string key)
            => Int(config, ch, section, key) is int v ? Math.Max(0, v) / 100f : null;
    }
}
