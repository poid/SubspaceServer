# Bots — server-side AI players

A plugin that spawns **fake players driven by the QS physics engine**, so people can play
against server-side bots without any external bot programs. Because the bots live inside the
server they add no network traffic and have full, authoritative knowledge of every player.

Status: **runnable, pending runtime validation**. The pipeline is wired end-to-end, the solution
builds, and [`PhysicsWorldProvider`](PhysicsWorldProvider.cs) now builds a real, configured physics
world for an arena (map + client settings + collision settings). What remains is to actually run it —
spawn a bot in a live arena and confirm it moves with correct physics — plus the real brains.

## How it works

Everything runs on the mainloop thread. Per attached arena:

```
real players ──position packets──▶ Callback_PlayerPosition ──▶ EnqueueCommand(ShipPositionUpdate
                                                                 + WeaponFire)
                                                                        │
                          (every 100 ms, IMainloopTimer)               ▼
   IBotBrain.Think ──▶ EnqueueCommand(ShipThrustInput / WeaponFire) ──▶ World.Tick()
                                                                        │
                          combat events (PlayerDied / WeaponHit) ◀──────┤
                                    │                                    │
                          FakeKill  ▼                        read Canonical.Ships[slot]
                                                                        │
                                            ToPositionPacket ──▶ IGame.FakePosition ──▶ clients
```

- **Combat authority is the physics engine, not the server.** Real players' weapon fire (carried
  in their position packets) is fed into the sim, the engine resolves hits/damage/deaths, and the
  module translates `PlayerDied` events into `IGame.FakeKill`. The server's own weapon/damage path
  is deliberately not used.
- **Positions** are mirrored in via `PlayerPositionPacketCallback` and emitted out via
  `IGame.FakePosition` — the same mechanism the Replay module uses.

### Files

| File | Role |
|---|---|
| [`BotsModule.cs`](BotsModule.cs) | Lifecycle, per-arena world, the real-player feed, the tick loop, combat-event handling, `?spawnbot` / `?killbots`. |
| [`PhysicsAdapter.cs`](PhysicsAdapter.cs) | The one seam: converts between `SS.Packets.Game` (pixels, `WeaponCodes`, `ShipType`) and QS (`1000`-coords, `WeaponTypes`, `ShipTypes`). |
| [`IPhysicsWorldProvider.cs`](IPhysicsWorldProvider.cs) / [`PhysicsWorldProvider.cs`](PhysicsWorldProvider.cs) | Builds a configured `ReplayController` for an arena. **The main unimplemented seam.** |
| [`PhysicsEventCollector.cs`](PhysicsEventCollector.cs) | Buffers physics events during `Tick` for post-tick handling. |
| [`IBotBrain.cs`](IBotBrain.cs) / [`Brains/OrbitBrain.cs`](Brains/OrbitBrain.cs) | Pluggable AI (`Think(in BotContext)`); the example brain just flies in a loop. |
| [`Navigation/INavigation.cs`](Navigation/INavigation.cs) | The navigation service **shape** — path/LOS/firing-position/region queries + the door/brick overlay feed. |
| [`Navigation/GridNavigation.cs`](Navigation/GridNavigation.cs) | Implementation: inflated walkability grid, region/portal decomposition, grid A* with door-wait cost + brick overlay, LOS. |
| [`Brains/NavSeekBrain.cs`](Brains/NavSeekBrain.cs) | Example of a brain consuming `INavigation`: path to a goal and steer the waypoints. |

## Navigation

`INavigation` is the one interface all four gameplay modes go through; they differ only in which
goal they ask for. It is a two-part model:

- **Static substrate** (built once per arena from `LevelArray`, since map geometry never changes):
  a walkability grid with walls inflated by ship radius, flood-filled into **regions separated by
  doors**, with doors as **portals** between regions.
- **Dynamic overlay** (pushed each tick by the module from the physics world): **door open/closed
  state** — a closed-but-cycling door is priced as a *waitable gate* (high-cost passable edge), not
  a wall — and **player-dropped bricks** as temporary fully-blocking tiles.

Queries: `TryFindPath` (global planner), `HasLineOfSight` / `TryFindFiringPosition` (combat and
passing want a firing position, not the target's tile), and `GetRegion` / `AreConnected` (door-gated
connectivity answered at region granularity).

The current implementation uses grid A*; the interface is shaped so the internals can move to **Jump
Point Search** (faster on these uniform-cost grids) and **D\* Lite** (incremental replanning as
doors/bricks change) with no caller change. `GridNavigation` depends only on a `LevelArray`, so it is
**independently testable right now** — you can build one from a hand-made level and exercise
pathfinding without the settings bridge being done.

## Build & layout requirement

This project references the physics engine by **project reference across repositories**. It
assumes the `QS` repo sits beside `SubspaceServer`:

```
Subspace Related/
├── SubspaceServer/        ← this repo
└── QS/
    ├── Physics/Physics Legacy Library/
    └── Libraries/...      ← Game Common Protocol Library, etc.
```

The reference is `..\..\..\QS\Physics\Physics Legacy Library\Physics Legacy Library.csproj`. If
the `QS` repo is missing or moved, the solution build breaks. Alternatives if that coupling is
unwanted: reference pre-built DLLs, or publish the physics engine as a NuGet package.

**Dependency footprint:** the physics engine depends on the QS *Game Common Protocol Library*,
which transitively pulls the QS networking/encryption/zlib/json stack into the plugin folder
(`Zone/bin/modules/Bots/`). These load in the plugin's isolated `AssemblyLoadContext`, so they
don't clash with the host, but it is heavier than a pure physics dependency. Trimming would mean
the engine depending only on the protocol *structs*, not the full networking library.

## Enabling it

1. Build the solution (requires the `QS` repo as above).
2. Load the module — add to `Zone/conf/Modules.config`:
   ```xml
   <module type="SS.Bots.BotsModule" path="bin/modules/Bots/SS.Bots.dll" />
   ```
3. Attach per arena — in the arena's conf, add `Bots` to `Modules:AttachModules`.
4. Grant the command capabilities — the commands are capability-gated like every server command, so
   add `cmd_spawnbot`, `cmd_spawnturret`, `cmd_botcount`, `cmd_botkey` (and `privcmd_botkey`) and `cmd_killbots` to the appropriate group file in `conf/groupdef.dir/`
   (e.g. `sysop`, alongside `cmd_makefake`). Without this, the commands are silently denied even
   though the module loaded. A public command `?foo` needs `cmd_foo`; a private/targeted one needs
   `privcmd_foo`. `cmd_listbots` is for everyone: the zone's `default` group has it.
5. In-game: `?spawnbot [combat|ball [<profile>] | learned [<model>] [<profile>]] [<ship>] [<freq>] [<name>]` and `?killbots` (`?man spawnbot`
   for the details). `<ship>` is a ship's name or its first three letters or more (`jav`, `levi`); the default is
   Warbird. In an arena without the module attached, `?spawnbot` refuses.
6. `?listbots [all]` (or `?spawnbot list [all]`, for those who may spawn bots) lists the arena's bots: how many of each
   kind, network and profile, then one line each with its freq, ship, kind, network, profile and where it came from (the
   arena's count, `?spawnbot`, `?spawnturret`, a turret placement, a load test). A standing bot meant to be learned that
   could not be says why. Past 30 bots only the counts are shown, unless `all` is given.
7. `?botkey <bot name> <key>` (or `:<bot>:?botkey <key>`) has a bot press one key once — `bullet`, `spread` (one shot
   with multifire on), `bomb`, `mine`, `thor`, `burst`, `decoy`, `repel`, `rocket`, `portal`, `warp` (to its portal, or
   without one at full energy somewhere at random) or `brick` — and says what came of it: the weapon that went out, the
   portal laid, where the warp took it, the brick asked for, or why nothing happened (none left, energy, weapons not
   ready, a safe zone). It is for checking that every key works; the brains choose their own keys.

Every key goes to the sim through `QS.Bots.BotKeys`, the same for the server, the trainer and the QS client. A brain asks
for a key in its `BotDecision`: `Fire` (bullets and bombs every tick it asks; repel, burst, thor, decoy once per decision),
`LayMine` (the bomb key laying a mine, once per decision), `MultiFire`, `AntiWarp`, and `Key` (portal, warp, rocket, brick, or the
ball throw, once per decision). A bot's brick is laid by the server, as a player's is: the arena's brick mode works out
where from the bot's position and facing, and the brick goes to everyone and back into the sim.

### Bot profiles

`?spawnbot combat|ball [<profile>] [<ship>] [freq] [name]` takes a profile: the built-in `easy`, `medium` or
`hard`, or one the arena's config defines. A `[BotProfile-<name>]` section either changes a built-in
profile (`[BotProfile-medium]`) or, with a `Base` key, defines a new one from a built-in. Only the keys
listed change; every other setting keeps the base value, and every setting's default is how the bots
played before it existed. Shares and multipliers are in percent. The full key list is in
[`BotProfileConfig.cs`](BotProfileConfig.cs).

The svs-league settings (`conf/svs-league/svs-league.conf`) define two, so every arena using them has them:
`league`, and `league-selective` (the same without the team settings, but taking only shots with a 30% chance or better
at any energy, as about one league player in five does). Comments must be on their own lines: text after a value is read
as part of it.

```ini
; From 18 real 4v4 SVS league matches (the Replay Tool's hitfit, firing and energy modes). Players hold ~28 tiles
; and back off as energy drops; near full energy they fire freely, long shots included, lower down only likely
; shots; below 30% they leave, ~60 tiles out, and come back at ~60%; they close in on an enemy under 20-25%.
; Spawn with: ?spawnbot combat league 100 Bot1
[BotProfile-league]
Base=hard
PreferredRange=28
EngageRange=40
BackOffStart=60
BackOffRangeScale=150
; every shot that can hit at 85%+ energy; below, a least chance rising in step to 80% at empty
FreeShotEnergy=85
MinHitChance=80
; under 30% energy, hold 60 tiles off until back to 60%
RetreatEnergy=30
ReturnEnergy=60
RetreatRange=60
; close to 22 tiles on an enemy under 25% (and under the bot's own energy), MinHitChance halved
FinishTargetEnergy=25
FinishRange=22
; with no teammate within 30 tiles, rejoin one rather than chase or retreat alone, or fight on outnumbered; never past
; the enemy
TeamRange=30
OutnumberedBy=1
; no bomb forecast to take 10% or more of a teammate's energy
TeammateBlastLimit=10
; Also available, off by default:
;   ValueShots=1                               hold shots not worth their energy (free at FreeShotEnergy and above)
;   JukeTicks=40 with JukeOffset=6             break the line every 40 ticks
;   HitChanceReaction=45                       ticks a target takes to start dodging, in hit chances (default: fitted to
;                                              league recordings, 4.5 for guns and 28 for prox bombs)
;   FireReserve=40                             no shot that leaves the bot under 40% energy, except a finishing bomb
;   FocusFire=25                               an enemy a teammate is attacking counts as 25% nearer (no gain offline)
;   CoverRange=40 with CoverEnergy=60          turn on whoever attacks a teammate within 40 tiles who is under 60% energy (no gain
;                                              offline)
;   StaggerRetreat=50                          stay in down to half the RetreatEnergy while teammates recharge (no gain offline)
```

None of these can be judged bot against bot (the offline harness's bots do not dodge like people): they follow what
league players did, and need checking in live play.

Whatever the profile, a scripted bot:

- **goes by an estimate of its enemy's energy,** from the shots and hits seen since the enemy came into play
  (`QS.Bots/Ai/FightWatch.cs`, one per arena). The sim's own figure for a real player is wrong, as it does not charge players
  for their shots, and players cannot see an enemy's energy either. `SeesTrueEnergy = 1` (the `ultra` profile) gives it the true
  figure. A teammate's true energy it always knows, as players do.
- **chooses multifire for its guns** by what a spread costs in this arena and how much wider it reaches, rather than leaving it on.
  Under the league settings that is nearly always single bullets, as league players fire. `MultiFire = 0` or `1` settles it.
- **passes over enemies in safe zones** and fights the nearest one outside.

#### Items, greens and decoys

`hard` and `ultra` use their items (`UseItems = 1`; `easy` and `medium` do not), each with its own key to turn it off or on.
The rules sit on top of whatever the bot is doing (`QS.Bots/Ai/ItemUse.cs`) and press at most one item per decision:

- **Burst** near walls only: each pellet is followed off the walls, and it is fired when those that would hit the enemy
  after their first bounce (a burst does nothing before) kill it or take `BurstEnergy`% (50) of its energy.
- **Thor** when a wall stops the guns (it turns to aim through the wall), or when it cannot afford a shot but the thor would kill.
- **Portal** at full energy with no enemy near (a safe point), or when chased, to come back to behind the chaser; **warp**
  to it away from fire that would kill it with no repel left, or once it lies behind the chaser. Without a portal, at full
  energy, it warps only when stuck.
- **Rocket** to a fight far off, or away from a chaser when low. `RocketStream = 1` also rockets into an enemy ahead to put
  a stream of bullets on it (off: it lost fights to bots).
- **Decoy** when an enemy near aims at it or has fire on its way, while it is low or chased.
- **Mine** behind itself when chased, at 60% energy or more, and only where a mine costs a fifth of a full tank or less.
- **Brick** across a passage it is chased through, narrow enough for one brick to close (`Lateral` brick mode, the default).
  The server lays it as it lays a player's (`IBrickHandler`, `IBrickManager`).
- **Antiwarp** on while an enemy is within its reach (`[Misc] AntiWarpPixels`, plus 8 tiles), off otherwise to save the
  energy (`UseAntiWarp`). The bot's position packets carry the bit, so a player near it cannot warp or portal away, as
  with any player's antiwarp. Learned bots with a profile do this too; ball games are left alone. And a bot no longer
  presses warp while an enemy's antiwarp would stop it.

`GreenRange` (hard and ultra 15 tiles) sends a scripted bot for a green near when it has nothing to fight. The sim picks it up
as Continuum does; the server is told with `IGame.FakeGreen`, which tells the other players and fires `GreenCallback`. Every
pickup the server announces, a bot's or a player's, goes back into the sim as S2C 0x08 does to a client: the green goes, and
the picker's teammates share the prize.

`FollowsDecoys` (all built-in profiles but `ultra`): each new decoy of the enemy it is after fools a bot with
`DecoyFooled`% chance (50). A fooled bot aims at the decoy until the enemy fires and the decoy does not, or one of its own
shots passes through it.

Against `hard` without items, in the trainer (league map, league settings plus 3 of each item, 3 lives): one on one, 671
wins to 483 over 1,200 fights (kills per death 1.13); 4v4, 213 to 170 over 400. Burst, thor and portal with warp each won on
their own; rockets into the enemy, mines while low or dear, and warping away when far from the fight lost, and were cut back
as above. With the league settings alone (no items, mines too dear) it plays exactly as before. The `BOTCOMBAT` line counts
each item used and greens taken.

### Learned bots

`?spawnbot learned [<model>] [<profile>] [<ship>] [<freq>] [<name>]` makes a bot flown by a trained network
(`QS.Bots/Brains/LearnedBrain.cs`). Networks are made by `Bots/QS.Bots.Learning` in the QS repository; put a run's
`model.qsbot` into `conf/bots` under the name it is to go by. Three come with the zone, all for Warbirds under the
svs-league settings: `duelist5.qsbot` and the older `duelist4.qsbot` for one on one, and `team1.qsbot` for 2v2 to 4v4.
`duelist5` was trained with items (3 of each): it presses its own, where ships have any, and still fights as well without
(it beats `duelist4` under the league settings 105-33, as ultra 178-41). Older networks use items by the scripted rules
when their profile has them, as Hard does. With a single file there, the name can be left out. Files are read when the server or an arena starts, so `?killbots` and `?recyclearena` are enough
to try a new one.

- **It flies only what it was trained with.** The file says which ship and which ship and weapon settings that was. With
  another ship, or in an arena that differs, `?spawnbot` refuses and names the differences; a standing bot
  (`[Bots] Brain = learned`, `Model = <name>`) becomes a combat bot and the log says why.
- **Of the profile it takes three things:** `ReactionTicks` (up to 25), `AimError` and `SeesTrueEnergy`. The default is
  `hard`.
- **It is not told the enemy's energy.** It works that out from the shots and hits it sees, as players do, and sees
  everything about the enemy as late as its reactions. The exception is the `ultra` profile (`SeesTrueEnergy`): it is
  told a player's energy as the player's own client reports it, and has next to no reaction delay. That is not a fair fight,
  and not meant to be. A network made before this existed (inputs version 1) takes no notice.
- **It switches multifire for each shot,** on for a spread and off for a single bullet, as the scripted bots do by
  their own reckoning.
- With nobody within 64 tiles, and to leave a safe zone, a scripted `hard` bot flies it.
- **It is taken round walls.** When a wall has stood between it and its enemy for a second and it is not behind on energy, the
  path-follower flies it until it has a clear line. The network itself only drifts there: it sees which way is open, not
  which way leads to the enemy.

`?watchdamage` works on any bot, as on a player: the module reports the hits the sim gives it, as a client would.

The `botduel` arena keeps one on freq 1, on the map it was trained on, for playing against. The `botteam` arena keeps
4v4 going there between freqs 0 and 1; a player in a ship takes one bot's place.

### Learned ball players

A network can also have been trained to play the ball game (`QS.Bots/Brains/LearnedBallBrain.cs`; the design is
`doc/bots-powerball-design.md`). It is used like the others (`?spawnbot learned <model>`, or `Brain = learned` with `Model = <name>`);
the file says which kind it is.

- **It needs a ball game with a goal on the left and one on the right** (`Soccer:Mode = 1`) and `BallGamePoints` attached, from which it
  knows the score. Elsewhere `?spawnbot` refuses, and a standing bot becomes a scripted ball bot.
- **It flies both teams' ships:** the Warbird on even freqs and the Javelin on odd ones unless told otherwise, under the settings it was
  trained with.
- **Of the profile it takes four things:** `ReactionTicks`, `ThrowTiles` (from how far it shoots: the tiles the ball flies), `ThrowBounces` (how many
  bounces it foresees in a throw) and `ThrowPixelsOff` (how far off its judgement is). The last three make it easier or harder: easy 30, 0 and 8,
  medium 35, 1 and 6, hard 40, 2 and 4, ultra never misses. `[BotProfile-<name>]` sets others; no new network is needed for it.
- **Its requests for the ball take time,** as a player's do: `Bots:CatchDelay` (60 ms). With 0 it would win every scramble by having no ping.
- It throws, lays portals, warps and uses rockets as players do, and goes round the other team's bricks. (The ball flies through bricks.)
- The ways round the court are worked out in the background when the first of them comes: a second or so and 180 MB for a court of 250 × 130
  tiles, a minute or two and up to 1.6 GB for the largest. Until that is done the bots cost more CPU; the log says when it is.

### Bots the arena keeps by itself

With a count in its config, an arena keeps that many bots without anyone spawning them:

```ini
[Bots]
; the most bots; 0 (the default) = none
Count = 6
; shared evenly over these freqs
Freqs = 0,1
; the bots of each freq take these in turn, so every freq gets the same mix
Profiles = medium,hard
Ships = warbird,javelin
; combat, ball, or learned with Model = <a file in conf/bots>
Brain = combat
; 1 (the default): each real player in a ship takes the place of one bot, one on the player's own freq if there is one
MakeRoom = 1
; 0 (the default): only while someone (spectators included) is in the arena
WhenEmpty = 0
```

Once a second the arena's bots are brought to what these ask for: added, removed, or replaced if something else took
one away (`?killfake`, a move to spectator mode). They are named `Bot 1`, `Bot 2`..., and enter where the arena spawns
their freq. Config changes apply at once; changing the freqs, profiles, ships or brain replaces the bots, while a
change inside a `[BotProfile-<name>]` section reaches only bots made after it. Bots from `?spawnbot` and turrets are
extra: they are neither counted nor removed.

- `?botcount [<count> | reset]` (capability `cmd_botcount`) shows or sets the count until the arena restarts or the
  config's count changes.
- `?killbots` also sets the count to 0, or the bots would be back within a second; `?botcount reset` undoes that.
- `?recyclearena` refuses while there are fake players in the arena: `?killbots` first. The recycled arena goes by its
  config again.
- A non-permanent arena with `WhenEmpty = 1` stays open for as long as it has bots.

**Arenas with matches.** Where the match modules keep a match apart from public play (`SS.Matchmaking.Modules.MatchFocus`
attached), the bots are on the public side: players in a match are not in the bots' sim, and do not take bots' places.
Such an arena needs `PublicPlayEnabled = 1`, and the bots public play freqs (0 to 9). An arena without `MatchFocus`
(`duel`) does not keep them apart: the bots would go after the players in its match boxes.

### Turrets

A turret is a bot that stands at a fixed spot, turns to the nearest enemy within its range and fires at it. It is
made for game types that need gun emplacements:

- **Damage, not energy.** It is created with a damage amount and dies only once it has taken that much. Hits come off
  that amount and never lower its energy; its energy and recharge still decide when it can fire. Its own weapons
  (its own bomb's blast) and environment damage (wormholes) cost it nothing. Shields, the flag-carrier modifier and
  safe tiles reduce a hit first, as for any ship.
- **Static.** The bot sim pins it in place (the `SetTurret` command in the physics library): repels, wormhole pull,
  bomb recoil and warps cannot move it. It still turns, at its ship's turn rate.
- **Weapons.** Bullets, bombs or both. With both it uses bullets up to its bomb range (default half its range) and
  bombs beyond. It can be given repels, and uses them on fire on its way while it has any. Nothing else.
- **Aim.** A bot profile (easy, medium, hard or a `[BotProfile-<name>]` section) gives its reaction delay, aim error
  and shot margin. It fires only when the shot would connect, and keeps no energy reserve.
- **Destroyed for good.** Its death counts as any player's (kill points, `KillCallback`), then
  `BotTurretDestroyedCallback` fires and it is removed once its explosion has played.

Three ways to place one:

1. **From a module**: `IBotTurrets` (in `SS.Core.ComponentInterfaces`, registered by this module) —
   `SpawnTurret(arena, new BotTurretOptions { X = 500, Y = 500, Damage = 3000, Bombs = true, Freq = 1 })` returns
   the turret's player; `RemoveTurret` removes one without a death; `TryGetDamageLeft` says how much damage it can
   still take. Subscribe to `BotTurretDestroyedCallback` on the arena to hear of destroyed turrets.
2. **By hand**: `?spawnturret <damage> [weapons=bullets|bombs|both] [range=<tiles>] [bombrange=<tiles>] [repels=<n>]
   [profile=<name>] [ship=<ship>] [freq=<freq>] [<name>]` places one on your tile (`?man spawnturret`). Needs the
   `cmd_spawnturret` capability. `?killbots` removes turrets too.
3. **In the arena's config**, placed when the arena starts:

```ini
[Turrets]
Placements = north,south

; X, Y and Damage are required. Defaults: Weapons=bullets, Range=30, BombRange=half the range, Repels=0,
; Profile=medium, Ship=Warbird, Freq=0, Name=Turret.
[Turret-north]
X = 512
Y = 400
Damage = 3000
Weapons = both
Range = 40
Repels = 2
Freq = 1
Name = North Gun

[Turret-south]
X = 512
Y = 624
Damage = 3000
Weapons = bullets
Freq = 0
```

### Logging

Each arena with bots logs a `BOTCOMBAT` summary once a minute, its bot count changes, and warnings. `Diagnostics = 1` in
its `[Bots]` section adds the debugging lines: each second `REWIND` (rollbacks and the sim's cost), `BALL`, and with 8
bots or fewer `CBT`, `DMG`, `NAV` and `MAP` per bot; and every `HIT`, `BOMB` and `DEATH`. That is hundreds of MB a day,
so it is off by default; it can be switched while the arena runs.

### Recording games with bots

The Replay module records bots like players: their positions, with energy and items, as the game module processed them
(they never arrive as packets), so a recording plays them back and can be analysed. Players' energy is in a recording
when their client sends it: in TeamVersus matches it always does (the match asks for it); outside a match only while
someone who can see energy spectates them, unless the arena sets `Misc:ExtraPositionData=1`.

`?spawnbot` will report "no physics world for this arena" only if the client settings can't be read
(e.g. the arena has none); otherwise a configured world is built on attach and bots simulate.

## Remaining work

1. **Runtime validation of the world bridge** — `PhysicsWorldProvider` is implemented (map →
   `LevelArray`, raw client settings → `GameSettings`, `CollisionArenaSettings` from the parsed arena
   settings). It builds and the 1428-byte settings layout matches by construction, but it hasn't been
   run yet: spawn a bot in a live arena and confirm it moves with correct physics (thrust/recharge),
   which is also the first real test that the server's `S2C_ClientSettings` bytes parse correctly in
   the QS `GameSettings`. Getting the raw bytes needed one small Core addition,
   `IClientSettings.GetClientSettingsData`.
2. **Velocity scale** — confirm the wire-`XSpeed`/`YSpeed` ↔ engine-velocity factor
   (`PhysicsAdapter.VelocityScale`, currently a placeholder) against the QS packet-ingestion code.
   The position (`1000`×pixels) scale is confirmed; velocity is not.
3. **Respawn** — re-add a bot's ship to the sim at a spawn point after its death delay.
4. **Real-player death policy** — a real client is normally authoritative over its own death.
   Decide whether server-side (physics) combat may kill humans, and if so sync energy/death so it
   feels right, before enabling PvP damage against real players.
5. **Energy / bounty** — emit these (via `ExtraPositionData`) so clients see bot health.
6. **Navigation upgrades** — the graph is wired but has known follow-ups: JPS + D\* Lite behind the
   existing `INavigation` methods; precomputed region-adjacency so `AreConnected` doesn't rescan door
   tiles; real brick span/expiry from `world.Canonical.Bricks`; and `DoorDelay`/`BrickTime`/ship
   radius sourced from arena settings instead of the placeholder constants in `BotsModule`.
7. **Real brains** — the four modes (defend stationary flags, retrieve/defend moveable flags, ball,
   team/solo combat) built on `INavigation` + steering. They share `NavSeekBrain`'s path-following;
   each adds goal selection (defended point, moving flag/ball, firing position behind an enemy).
8. **Steering** — replace `NavSeekBrain`'s minimal face-and-thrust with arrive/braking behaviour and
   physics look-ahead (clone + step the sim a few ticks to reject a thrust that would hit a wall).
