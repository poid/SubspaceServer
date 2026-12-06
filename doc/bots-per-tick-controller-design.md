# Bots: per-tick control and hit-checked fire — design draft

Status: steps 1–3 of §5 committed, not yet validated live. Step 4 so far is offline only (bot-vs-bot duels): a
wider shot margin always lost (wasted energy), so Hard's is 0 and the margin is now a handicap for Easy and Medium;
the reaction delay barely matters against bots, which don't dodge, and needs tuning against people. Combat bots
with no enemy in radar now head for the middle of the map (`SeekCentre`), so Easy bots (30-tile radar) find
fights. The bomb roll never fired (its low-bit hash never hits 0 on 10-tick decision spacing).
Item 4 built (uncommitted): physics `TryEstimateIncomingDamage` (enemy fire on its way to a ship, swept against the
contact box at whole ticks, walls, alive time, one pellet per volley; matches the sim on 1000 random shots); bots
refresh it every tick, dodge off its line once it reaches the profile's `DodgeDamageFraction` of max energy (or is
lethal) for `ReactionTicks`, repel only fire that would kill within 25 ticks (one item per decision, via
`ITickControlledBrain.Decisions`). In bot duels dodging and repels win (Medium +19% and +38% kills).
Weapon choice (uncommitted) replaced the bomb rules: each bot's `WeaponPlan` rates its gun and bomb keys once per
settings change (`WorldState.SettingsVersion`, `TryGetFireProfile`) and ship upgrade, by what a key gains on the enemy
per tick — damage × chance to connect, less its own energy cost (energy is life) — and leads with the better one; the
other key fills in, and a finishing bomb goes out, only when that shot gains more than the lead would in the time it
holds the keys. The chance to connect is worked out per shot (flight time vs how far the target thrusts clear after a
20-tick reaction) and scaled by each bot's `HitRecord` of expected vs actual hits, which the pump feeds from
FireCommitted and WeaponHit (shrapnel and burst pellets left out via the hit's new `IntC` word); BOTCOMBAT prints the
bots' mean record as `odds gun/bomb`. Bot duels: no-guns, costly-bullet and strong-bomb zones now win, the default zone
is level with bullets only; the record changes little against bots (worked-out chances alone score the same), so its
value has to be shown against people.
Item 3's recharge and rush rules lost or did nothing against non-dodging bots. Pursuit was also changed: `PursueEnemy` steers its velocity
(`BotSkills.Pursue`) because nose-pointing pursuit at top speed circled forever. Step 2
needed two more physics helpers: `TryPredictShotHit` against a caller-given target position/velocity (for the
reaction delay) and `GetFireEnergyCost1000` (the exact fire cost), plus an O(1) `ReplayController.TryGetShipSlot`.
Covers items 1 and 2 from the Zero-bot comparison.
Energy discipline (item 3) and damage-weighted threats (item 4) come later and plug into the same
per-tick loop described here.

Repos touched:

| Repo | Part |
|---|---|
| QS Physics (`Physics Legacy Library`) | New query: will a shot fired now hit this ship? |
| QS Bots (`QS.Bots`) | Brains get a per-tick control step; `EngageEnemy` fires on the hit check |
| Server (`D:/ss-bots2`, `src/Bots`) | Pump calls the control step every tick; guns fire every tick, items once per decision |

## 1. What happens today

- `ThinkAllBots` runs every `Bots:ThinkInterval` (default 100 ms, `BotsModule.cs:108`).
- `UtilityBrain.Think` only re-decides every `ReactionHeartbeats` calls (Easy 4, Medium 2, Hard 1).
  In between it returns the previous `BotDecision` unchanged — the same target rotation, thrust and fire.
- The pump steers every tick from that held decision, but presses the fire key only on the first tick
  after a new decision (`NewDecisionPending && sub == 0`).
- `EngageEnemy` fires when the facing is within `FireAlignTolerance` ring positions of the lead
  solution (Medium ±3 = ±27°, Hard ±2 = ±18°), computed when the decision was made.

So a Medium bot aims from 100–200 ms-old positions, gets at most 5 fire attempts a second, and each
attempt fires if the facing was roughly right at that one instant — whether or not the shot can hit.

Zero runs its whole tree every 10 ms tick and fires only when the bullet's actual path crosses the
target's box at the lead point.

## 2. Physics: `TryPredictShotHit`

A new query in `WorldState.Queries.cs`, next to `TryFindIncomingThreat` (it is the same sweep,
pointed the other way):

```csharp
// Would a weapon fired by `shooterSlot` on the next tick, facing `rotation`, hit `targetSlot`?
// Builds each pellet exactly as the spawn code does — origin, inherited velocity, double-barrel
// offset, multifire spread — and sweeps it against the target's linear path. `marginPx` widens the
// target box (0 = the real hit box). Hit only if the straight path to the impact point is clear of
// walls and the impact comes before the weapon's alive time ends.
public bool TryPredictShotHit(int shooterSlot, int targetSlot, WeaponTypes weapon, int rotation,
                              int marginPx, out int ticksToHit)
```

Why in the physics library rather than `BotSkills`:

- The spawn trig (`DirectionSinCos`, `GetDoubleBarrelOffset`, `MultiFireAngle`) is `internal` there
  and bit-exact. A copy in QS.Bots using `Math.Sin` would drift from what the sim actually spawns.
- It can be tested against the sim itself (see §6).

Details:

- **Facing used.** A tick runs the motion pass (turn and thrust keys, then the motion step) before the
  action pass (fire). So a shot pressed for `CurrentTick + 1` leaves along the facing *after* that tick's
  turn, with the velocity after that tick's thrust; the ship's position has not moved yet. The query
  takes the facing as a parameter. The simplest exact use: on a tick the bot fires, it does not turn,
  and passes `Ships[self].Rotation`. (The shooter's own thrust on that tick is not modelled; it is a
  fraction of a pixel per tick.)
- **Pellets.** Bullet: one, two with `DoubleBarrel`, plus two spread pellets when multifire is on.
  Any pellet hitting counts. Bomb / prox / thor: one.
- **Sweep.** Weapon `p + v·t`, target `q + u·t` (linear, as `TryFindIncomingThreat` already assumes).
  Hit when the Chebyshev distance drops below `target radius + weapon hit band + margin` (reuse
  `AxisWithin` and `WeaponDangerRadius1000`) for some `t` in `[0, alive time]`.
- **Walls.** `HasLineOfSight(origin, impactPoint)`. Bouncing bullets are treated as straight — the
  check is for direct hits only.
- **Cost.** A few multiplies per pellet plus one tile walk to the impact point. No allocation.

`ReplayController` gets the usual ID-based wrapper, like `TrySolveIntercept`.

## 3. QS.Bots: decide slowly, control every tick

### 3.1 Interface

Brains that want per-tick control implement a second interface; others keep today's behaviour:

```csharp
public interface ITickControlledBrain : IBotBrain
{
    // Called every sim tick between decisions. Think() still runs on the decision cadence and
    // chooses WHAT to do; Control() works out HOW to do it this tick from fresh world state.
    BotDecision Control(in BotContext ctx);
}
```

`StraightBrain`, `OrbitBrain` and `NavSeekBrain` are unchanged.

### 3.2 UtilityBrain

- `Think` keeps the strategy, perception and scoring and stores the winning action, its perception
  and a decision-tick seed. It still returns that action's `Execute` result, so nothing else changes
  on the decision tick.
- `Control`:
  1. Refreshes the stored perception: the target's position and velocity are re-read by ID
     (`TryGetPlayer`). If the target has gone (dead, spectating, left), returns `Coast` until the next
     decision.
  2. Applies the reaction delay (§3.4).
  3. Calls the chosen action's `Execute` with the refreshed perception.

Actions don't need a new method: `Execute` is already the controller, it just gets called every tick.
Threat perception stays on the decision cadence for now; item 4 reworks it.

### 3.3 Things that must not run every tick

Two existing behaviours assume `Execute` runs once per decision. Both get tied to the decision tick:

- **Aim jitter.** `BotSkills.Jitter(aim, err, CurrentTick, slot)` re-rolls every tick, which would make
  the ship wobble. Use the decision tick instead, so each decision holds one aim error.
- **Bomb roll.** `EngageEnemy`'s 1-in-8 bomb roll also uses `CurrentTick`; every tick it would bomb far
  more often. Roll once per decision. (Item 3 replaces the roll with Zero's rule: bomb only on top of
  bullets already heading at the target.)

### 3.4 Difficulty

Deciding less often no longer slows the aim, so difficulty moves to these knobs:

| `BotProfile` field | Easy | Medium | Hard | Meaning |
|---|---|---|---|---|
| `ReactionHeartbeats` (kept) | 4 | 2 | 1 | How often the bot picks a new action |
| `ReactionTicks` (new) | 25 | 12 | 5 | How old the target state the controller sees is |
| `AimErrorPositions` (kept) | 3 | 1 | 0 | Now held for a whole decision |
| `ShotMarginMaxPx` (new) | 40 | 24 | 0 | Box widening at full energy; shrinks to 0 at empty |
| `FireAlignTolerance` | — | — | — | Removed: the hit check replaces it |

**Reaction delay.** Each bot keeps a ring of its target's (position, velocity) for the last 32 ticks,
reset when the target changes. `Control` reads the entry `ReactionTicks` back, extrapolated to now
along that old velocity — the bot reacts to a turn or a dodge only after the delay. With a new target
and no history yet, it holds fire until the ring has `ReactionTicks` entries. That doubles as an
acquisition time.

**Energy-scaled margin.** As in Zero, the bot sprays while healthy and only takes sure shots when low:
`margin = ShotMarginMaxPx × energy / maxEnergy`. The numbers above are starting points for tuning;
Zero uses up to 3× the ship radius (about 40 px on a warbird).

### 3.5 EngageEnemy fire gate

Replaces `IsFacing(rotation, aim, FireAlignTolerance) && WeaponReady`. Fire when all of these hold:

- weapon ready (`NextWeaponFireTick`) and enough energy for the shot;
- the bot is not on a safe tile (a shot that passes its checks there zeroes the ship's velocity);
- `TryPredictShotHit(self, target, weapon, Ships[self].Rotation, margin)` is true.

The facing is the ship's actual current rotation, not the aim target, so the bot fires the moment it
turns onto a hitting line — including lines a strafe or the target's motion create.

## 4. Server: BotsModule pump

In the per-sub-tick loop that already steers each bot:

1. If `bot.Brain is ITickControlledBrain c`, build the `BotContext` (it is a struct; reuse the
   `BallView` built at the last think) and call `c.Control`. Otherwise use `bot.Decision` as today.
2. Steer from that tick's decision (`SteerShip`, reverse thrust) as now.
3. Fire:
   - **Every tick:** `Bullet`, `BouncingBullet`, `Bomb`, `ProximityBomb`, whenever the tick's decision
     asks. The sim's fire delay and energy checks still govern the real rate; `FireCommitted` still
     drives `CaptureBotFires`.
   - **Once per decision**, as today: `Repel`, `Burst`, `Thor`, `Decoy` and the other items. Pressing
     them every tick would dump a whole inventory in a second (`RepelDefensive`'s condition stays true
     until the enemy moves away).
4. Ball kick: still latched from `bot.Decision` on the decision tick (`KickPending`); `TryBotKick`
   already turns the ship per tick.
5. Dead check: re-read `DeathRemainingTimer` / `EnterDelayRemaining` per tick instead of trusting the
   `IsDead` flag from the last think, so a bot that dies mid-window stops at once.

### Counters

Add per-arena counters to the periodic diagnostics line so before/after can be compared:

- bullets and bombs fired, and how many hit (from the sim's hit events where the shooter is a bot);
- kills and deaths per bot per minute;
- energy spent per kill.

### Cost

Per bot per tick: one target lookup, one intercept solve, one shot prediction (up to four pellets and
one tile walk), plus the action's steering. The steering is the unknown: `Navigate` (path follow,
`AvoidWalls`, `SlideAlongWalls`) used to run 5–10 times a second and will now run 100. Measure it with
a new `ctrl=` split next to `think=` in the diagnostics line. If it is too slow, the navigating actions
cache their heading and refresh it every few ticks; aiming and the fire check stay per tick.

## 5. Order of work

1. Physics: `TryPredictShotHit` + tests (§6). Commit on its own.
2. QS.Bots: `ITickControlledBrain`, `UtilityBrain.Control`, target ring, profile fields, jitter and bomb
   roll per decision, new fire gate.
3. Server: pump changes, counters, `ctrl=` split.
4. Measure (§6), then tune margins and reaction ticks.

## 6. Validation

**Predictor vs the sim.** In `Physics.Tests`: generate a few thousand random shooter/target setups
(positions, velocities, rotations, ship types with and without double barrel and multifire). For each,
ask the predictor, then actually fire in a copy of the world, step it for the alive time with both
ships coasting, and record whether a hit event came. Expect near-total agreement with `marginPx = 0`;
mismatches should only be grazing cases and bounced shots. A few named cases on top: point blank,
target behind a wall, target outrunning the bullet, shooter moving fast sideways.

**Bot behaviour.**

- Bot-vs-bot arena, 8 Medium bots, 10 minutes, before and after: hit rate, kills per minute, energy
  per kill from the new counters. Expected: far fewer wasted shots, a higher hit rate, faster kills.
- `ctrl=` time at 40 bots, to confirm the pump still runs in real time.
- A live session against you, which is the real test.

## 7. Decisions needed

1. **Predictor location** — physics library (recommended, above) or a looser copy in `BotSkills`.
2. **Difficulty defaults** — the `ReactionTicks` and `ShotMarginMaxPx` values in §3.4 are guesses to
   tune from.
3. **Threat freshness** — leave dodge decisions on the decision cadence until item 4 (recommended), or
   refresh `TryGetImminentThreat` every tick now as well.
