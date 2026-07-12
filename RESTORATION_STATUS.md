# AutoCore restoration — state of things (v296, 2026-07-12)

A running summary of the server-side systems worked on in this fork, what's live, what's WIP, and known
issues — written so another dev can find overlaps against their own WIP. High-level only (no client
addresses). Build tag lives in `AutoCore.Utils/BuildInfo.cs` (`MissionSyncBuildTag`); each system below
notes the rough version it landed at.

## How it's driven
- Build/deploy via the repo-root `build_servers.bat` (stop first with `stop_servers.bat`); it syncs the
  Launcher bin from project outputs and cross-checks the source vs deployed build tag. Do **not** build
  `.Game` alone — it doesn't deploy.
- Assets come from the client install: `clonebase.wad` (binary: clonebases/missions/skills/prefixes) and
  `wad.xml` (readable DB-table rows — continents, exploration areas, loot tables, creature enhancements,
  **vehicle templates**). Maps are `.fam` files packed inside `maps*.glm`.
- GM/diagnostic chat commands exist (`/gmhelp` lists them): `/loot`, `/warp`, `/kill`, `/damage`, stat
  setters, `/contunlock`, `/missionguard`, `/finalexamcar`, etc.

## Systems (server-side)

### Missions & reactions
- **Reaction dispatcher** implemented for the real gameplay types: `GiveMission`, `CompleteObjective`,
  `FailMission`, `Create`/`Delete` (forward-only client reveal/clear — no server ghost spawn), `Activate`
  (cascades to a target Trigger's reactions server-side, **and now to a SpawnPoint** — see below),
  `VariableSet`, `MakeInvincible`/`SetFactionFromVar`, plus the client-cosmetic passthroughs. The `0x206C`
  GroupReactionCall forward is the client's mirror channel; server handlers change state and emit **no**
  competing objective opcode (avoids double-apply).
- **Triggers**: collision (point-in-volume per network tick), conditional/remote (re-evaluated on
  VariableSet), and Activate-cascade paths all funnel through `TriggerManager.FireTriggerReactions`, which
  honors `ActivationCount` (one-shot caps) and `ActivateDelay` (deferred fire via a reentrancy-safe timer).
  Per-object on-death `TriggerEvents` fire on any entity's death.
- **Logic variables** (`LogicVariableStore`): type 0 (const/flag), 9 (has-completed-mission), 11
  (has-active-mission), 12 (has-active-objective), and **7 (player-health-percent)** are evaluated; others
  fall back to stored/init value.
- **Tutorial (map 707, Ark Bay)** is fully playable start→Final Exam: on-load `GiveMission` grant, the
  Rogers/Kelly/Gunny chain, dialog turn-ins, journal refresh, objective advance. The bespoke tutorial
  bookkeeping was largely retired in favor of the protocol-native pipeline (data-driven on-load grant;
  ~1000 lines of dead/legacy grant machinery removed across R7 Stages 1–2). The `714` "Bastions II"
  collision guard is data-driven from the starter mission's seq-0 objective. `UseObject` now honors the
  client-supplied objective id for multi-interaction disambiguation.
- **Continent unlock/relock** (`UnlockContObj`/`RelockContObj`) with per-character exploration persistence.

### The map-707 gates (RE'd + fixed)
- **Airlock**: a 5-stage FX corridor + two invisible physics barriers whose deletes were buried behind
  long native delays. AutoCore has no server physics, so a barrier is client-enforced and the server's
  Delete-forward is the only lever — the whole failure was timing. Fix: on airlock entry, deterministically
  forward both barrier deletes on a short fixed clock (speed-proof), suppress the auto re-close timer, and
  re-seal only on Guns-of-the-Expansion turn-in. Live-confirmed.
- **Final Exam template-vehicle car** (mission 3037, "Defeat Gunny Sioux"): the objective kills **template
  vehicle #580** (a `tVehicleTemplate` composite = chassis 12425 + turret + armor + driver + HP + name,
  parsed from `wad.xml`, NOT a clonebase). New server subsystem: `Vehicle.InitializeFromTemplate` (mirrors
  the client's build), `SpawnPoint.SpawnTemplateSlot`, `Activate`-of-a-SpawnPoint routing, a `TemplateId`
  identity used for kill-credit, on-death trigger carry (car death → GunnyII + Back Range unlock), the
  ghost stream carrying the template id, and a `GhostVehicle` null-`DBData` crash-guard. Gated behind
  `/finalexamcar` (default on as of v296). **Live: car spawns, is killable, mission completes.** Known
  gaps: name colors teal not white (owner/faction display — under investigation), no chase/return-fire AI
  (car is stationary), the 2nd Gunny spawns at load instead of on death.
- **SCAB field / repair pads** (mission 3050): completes when vehicle health hits 100% on a pad (the
  type-7 var). New `RepairPadManager` heals a vehicle parked on any repair-pad object; type-7 var now
  evaluated. Live: mission completable.

### Combat
- Server-side cone/arc fire (per-slot front/turret, world-aim, miss-gate, crit flag), per-class damage
  table, Theory-penetration, AoE splash, demolishable/crumble world objects, kill-objective credit
  (by CBID, and by TemplateId for template vehicles), last-stand mechanic. Weapon max = damage cap;
  progression is better weapons, not attributes. Parked: external projectile *visual* for
  launcher/laser-class weapons (muzzle flash only).

### Vehicles, inventory, characters
- Vehicle create wire (9-module type→offset map), derived stats (HP/power/heat), power-distribution
  triangle, combat/battle modes (class battle-mode skills). Inventory grab/drop/equip/unequip/stacking;
  loot tables + roll-from-table; item delivery to cargo. Character stats persistence + attribute effects
  on combat. NPC spawn: data-driven counts/respawn/enhancement tiers (elites/champions from
  `tCreatureEnhancement`). Exploration/fog reveal on the real per-area system (removed a premature
  tutorial pre-seed that caused on-spawn "You discovered" spam).

## Known issues / WIP (as of v296 live test)
- **Final Exam car name is teal, should be white** (retail = friendly duel color). Attaching the driver
  creature as owner did not change it — needs more work on how the client derives a vehicle's name color.
- **Backrange (map 693) progression is rough**: the map-change portal shows red (continent-unlock not
  firing on the follow-up), locked "red" portals are crossable anyway, crossing removes the sending
  mission from the journal, no next mission appears, and there are periodic "Lost connection" popups with
  the ping meter flattening (>5000ms) shortly after arrival. Not yet investigated.
- **INC airlift drop-in** (Gunny's repaired car onto the pad) is unreliable to trigger.
- **No AI for template vehicles** (movement along a path / return fire). Car spawns stationary.
- **Medals + non-currency reward delivery** unimplemented — mission rewards beyond credits ("Clinks")
  aren't handed to the player anywhere.
- **Mission persistence**: completion is session-only (no quest DB table) → relog restarts the tutorial.

## Notes for cross-referencing
- `lib/TNL.NET` is a bundled dependency; our changes never go inside that submodule.
- Detailed reverse-engineering notes (with client offsets) are kept **out** of this repo intentionally.
