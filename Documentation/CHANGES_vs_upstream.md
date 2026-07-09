# AutoCore — Changes vs. Upstream (floppypancakes4u)

This document catalogs everything this fork changes relative to the upstream reference
(`Referemce_AutoCore-master_from_floppypancakes4u`). It is organized by subsystem, and
within each subsystem into three buckets:

- **Edits** — existing upstream files whose behavior we changed.
- **New features** — files/systems that did not exist upstream and are working.
- **WIP** — implemented but not finished, disabled behind a flag, or awaiting live confirmation.

All work is **server-side only**. No game/client files are modified (no `clonebase.wad`,
no `wad.xml` edits) — every behavior below is produced by the server. Feature-level detail
only; low-level client/RE internals are kept in the private notes, not here.

> **Status legend:** ✅ Done · 🟡 Partial · 🧪 Experiment/awaiting live confirm · ⛔ Disabled stub

---

## 1. Combat & Damage

Server-authoritative weapon-fire pipeline. The client is display-only for player damage, so
the server owns the entire hit/damage/crit formula and streams results to the client.

### Edits
- **`Entities/Vehicle.cs` — combat/cone-fire rewrite.** Upstream fired exactly **one** weapon
  per tick (front *or* turret *or* rear) and required a single hard-locked target. The fork
  fires **every armed slot each tick**, each with its own cooldown and its own aim axis
  (front = fixed-forward, turret = wanted-turret-direction, rear = behind). Adds cone target
  acquisition (arc + range + spray-cap, full 3D so overhead props aren't hit), a correct
  hostility gate (creatures/vehicles by faction first, then demolishable/mission-kill props),
  area-of-effect splash for explosive weapons, per-tick multi-hit damage packets, mission
  kill-objective crediting on kills, and deferred destruction of world-destructibles so the
  client plays debris FX instead of snapping. Building/prop break loot is rolled on destruction.
- **`Packets/Sector/DamagePacket.cs` — damage wire format finalized.** Upstream was an
  experimental single-hit stub ("wire format not fully reverse-engineered yet"). Rewritten into
  the verified multi-hit damage packet: one packet carries every target hit this tick, each with
  its own damage value and crit flag. Fixes the earlier bug where every hit rendered as a crit.

### New features
- ✅ **`Combat/DamageCalculator.cs` (new).** The full server damage formula. Per target it runs:
  hit/miss roll (inanimate targets always hit; creatures/vehicles roll attacker accuracy vs.
  victim defense with an anti-farm level-gap gate), a **per-class attacker damage scalar**
  (tank/bruiser 1.35 · healer/buffer 1.15 · summoner 1.0 baseline · ranged 1.23 — live-confirmed:
  Commando ×1.35 vs. Lieutenant ×1.0), per-channel damage rolls + per-level bonus, **Theory→armor
  penetration** (attacker Theory shaves victim resistance before mitigation), spray-distance
  falloff for secondary cone targets, and a crit chance/damage model driven by Perception. All
  tunable magnitudes are exposed in one constants block. Character attributes (Combat/Perception/
  Theory) are live inputs.
- ✅ **`Packets/Sector/SkillStatusEffectPacket.cs` (new).** Server→client skill status-effect
  application (skill id + level + duration + target list); the client resolves the skill locally.
  This is skill/boost infrastructure (e.g. a server-triggerable speed lever), currently wired only
  to a `/`-test chat command — not part of the weapon-damage path.

### WIP
- 🟡 **Theory penetration** — shipped and deployed, but its effect is near-invisible on low-armor
  targets; needs a high-Theory attacker vs. a high-armor victim to confirm the per-point magnitude.
- ⛔ **Crit offense/defense gear stat** — the crit structure is modeled, but the gear-driven
  "criticals vs. creatures/vehicles" terms are hardcoded to 0. Faithful for the current
  un-enhanced-gear state; gated on the equipment enhancement/prefix system (not built).
- ⛔ **Ram / collision damage** — no server collision tick exists; a ram kill sends no packet
  (no damage number, no loot). Shared foundation the rear deployables also need.
- ⛔ **Missiles / flying projectiles** — combat is instant-hit; no bullet object is spawned or
  networked, so launchers deal damage with no visible projectile. (AoE splash *is* now modeled.)
- ⛔ **Rear weapons = deployables** (mines/spikes/oil) — the rear slot fires an inert cone; the
  real deployable-hazard-object subsystem does not exist, so rear weapons produce SFX only.
- ⛔ **Combat-mode stances** — server-side placebo; stance changes apply no damage/defense modifier.
- 🧹 **Diagnostic probes/logs** still drive the "Miss"/damage-number floating text and remain in
  the fire path; flagged for stripping.

---

## 2. Inventory (Cargo, Equip, Stacking)

The **entire inventory subsystem is a fork addition** — upstream has no `Inventory/` folder and
no inventory packets. Grab/drop/equip/unequip/swap/stack/collapse are all live-confirmed.

### Edits
- **`Entities/SimpleObject.cs`** — widened members so the new model can read/mutate them:
  public stackable `Quantity`, computed `IsStackable`, public grid position, and a
  `LastEquippedSlot` so an unequipped module re-equips into the correct hardpoint.
- **`TNL/TNLConnection.Sector.cs`** — the entire inventory-handler suite (upstream 14 KB → fork
  69 KB on this partial class): grab (whole + partial split), drop (place/swap/recombine/snap-back),
  equip/unequip, sort/collapse, item-use ACK, plus a cursor-state safety net that guarantees a real
  item is never destroyed on a failed drop. Ground pickup now delivers loot into cargo and destroys
  the ground copy (distance-gated).
- **`TNL/TNLConnection.cs`** — dispatch wiring for the new inventory opcodes.
- **`Constants/GameOpcode.cs`** — added the inventory opcode enum values.

### New features
- ✅ **`Inventory/CargoGrid.cs`** — server-authoritative 6-column cargo grid mirroring the client
  geometry: footprint from clonebase size, first-fit placement, atomic moves that never orphan an
  item, and a placement-order list that is the sort/collapse tiebreak (debugger-verified).
- 🟡 **`Inventory/EquipSlot.cs`** — vehicle equipment slot map (armor, power plant, wheels, three
  weapon mounts, melee, ornament, race item, ignition, hazard). Ignition/Hazard are placeholders
  with no backing server field.
- 🟡 **`Inventory/InventoryDropCoords.cs`** — drop-wire classification/decode helper. Only the
  cargo-cell resolver is live-used; the pixel-decode layer is documented dead code (see WIP).
- ✅ **Grab/Drop/Equip/Unequip/Use/AddItem/Sort packets** (`Packets/Sector/Inventory*Packet.cs`) —
  the full request/response packet set including split-grab, swap, recombine-concatenate, live
  loot-delivery add-item, and fire-and-forget sort/collapse.
- ✅ **Off-grid held-item cursor engine** (in `TNLConnection.Sector.cs`) — ties the packets to the
  grid: floating-cursor grab, cargo↔cargo swap, drag-equip into an occupied hardpoint without
  orphaning, RMB-equip with a reserved swap cell, unequip-to-cargo, merge-on-loot / whole-grab /
  partial split / recombine-on-drop stacking with authentic caps.

### WIP
- 🟡 **Item-use has no effect** — consumables/skill-items are acknowledged but do nothing and are
  not consumed; the effect must run through the not-yet-wired server skill system.
- ⛔ **Jettison-to-world (ItemDrop) unhandled** — dragging an item off the grid into the world does
  nothing server-side (logs "Unhandled Opcode"); needs a remove-from-cargo + ground-spawn + ack.
- 🟡 **Persistence** — *headline gap:* all inventory mutations are session-only. No cargo DB schema;
  equip + cargo revert to the DB starter loadout on relog, and looted/spawned items vanish.
- 🟡 **Sort-by-Type** for multiple same-type weapons is approximate (the client owns a sub-key the
  sort packet never transmits), so exotic same-type layouts can diverge.
- 🧹 **Pixel-decode layer** in `InventoryDropCoords` is largely dead code (bypassed by reading the
  client-resolved cell directly); deletion candidate.
- 🔒 **Ground-pickup validation** is distance-only — no loot-ownership/eligibility check (a forged
  in-range pickup could dupe-into-cargo + destroy nearby world SimpleObjects; player cars are not
  SimpleObjects, so they're out of this path).
- 🟡 **Loot factory returns null for several item types** (gadget/kit/accessory/race-item/ornament/
  vehicle/commodity), so those rolled drops vanish before delivery — needs a generic fallback.

---

## 3. Missions & NPC Interaction

Server-side mission grant/objective/turn-in engine plus NPC "press X" interaction. Live-working
for the tutorial chain (Rogers turn-in, Kelly deliver, the full patrol chain).

### Edits
- **`Packets/Sector/MissionDialogResponsePacket.cs`** — reshaped the client→server dialog OK/accept
  parse to an explicit accepted-flag layout.
- **`Packets/Sector/FailMissionPacket.cs`** — fixed the mission-fail/remove packet to write the
  mission id at the offset the client actually reads; used to scrub a stale retail journal stub.
- **`Structures/CharacterQuest.cs`** — added `PopulateFromAssets()`: missions can exceed the
  8-slot wire format (one tutorial mission has 19 sequential objectives), so runtime progress
  arrays are resized and seeded from asset data; the wire still serializes the first 8 slots.
- **`Mission/Requirements/ObjectiveRequirementUseItem.cs`** — parser fix: upstream had a copy-paste
  bug assigning four distinct XML flags all to one property, so they never parsed. One of them
  drives the channeling use-item path.
- **`Packets/Global/ConvoyMissionsResponsePacket.cs`** — rewrote the journal mission-list packet to
  the layout the client expects (a mis-written field was causing the client to drop the whole list),
  with a `FromCharacter(...)` factory.

### New features
- ✅ **`Managers/NpcInteractHandler.cs` (new, ~1200 lines).** The central NPC/world-object interaction
  and mission engine: use-object handling with a range gate, use-item objective completion (with a
  server-tracked progress channel), NPC dialog building (turn-ins → in-progress → offerable),
  server-authoritative patrol proximity checks, kill-objective crediting, mission grant, and reward
  delivery (XP + credits).
- 🟡 **`TNL/TNLConnection.Missions.cs` (new, partial class).** Per-connection mission sync/scheduler.
  Now uses the **authentic data-driven on-load mission-grant path** (fires the map's designated
  per-player grant reaction) instead of the old hardcoded tutorial replay, plus staggered
  delivery/retry timers and delayed dialog/finish/objective pumps. Much of the older bespoke
  tutorial-gate scaffolding is present but disabled (see WIP).
- ✅ **`Constants/MissionObjectiveState.cs` (new)** — delta-state enum (None/New/Update/Delete) for
  objective packets.
- ✅ **`Packets/Sector/MissionUpdatePacket.cs` (new)** — server→client mission add/remove stub.
- ✅ **`Packets/Sector/NpcMissionDialogPacket.cs` (new)** — the mission-dialog opener packet.
- ✅ **`Packets/Sector/ObjectiveStatePacket.cs` (new)** — objective update with a dual-mode
  per-slot-progress path (the fix for tutorial blank turn-in and the kill-objective progress
  mechanism).
- ✅ **`Packets/Sector/CompleteDynamicObjectivePacket.cs` (new)** — mission finish/advance packet
  used by patrol/use-item/kill advances and completion.

### WIP
- ⛔ **Generalized client objective-node activation — the core NPC-interact gap.** Only the
  hardcoded tutorial mission builds the client-side objective node that makes a mission-target NPC
  interactable. For any *other* granted mission, the server adds the quest and sends the journal
  update but never creates the client node, so those NPCs never get a "press X" prompt.
- ⛔ **Gunny (and other non-tutorial mission-target NPCs) non-interactable** — a direct consequence
  of the above: his "Guns of the Expansion" deliver-target node is never created client-side.
- ⛔ Several **legacy tutorial-gate/re-prime paths are hard-stubbed** (`ScheduleTutorialGrantBefore-
  Dialog`, `SendTutorialMissionPrimeBeforeFinish`, the bespoke gate-proximity triggers) — retired in
  favor of the generic trigger/condition/variable system but not yet deleted.
- ⛔ **Full convoy-info packet OFF** — it crashes the client even with heavy padding; needs more RE
  before re-enable.
- 🟡 **Quest state not persisted** — session-only; stale in-memory tutorial state is dropped on each
  tutorial-sector entry so relog doesn't soft-lock the grant.

---

## 4. Loot, Spawn & Creatures

Loot delivery, authentic spawn density + respawn, and the creature enhancement-tier system.

### Edits
- **`Managers/LootManager.cs`** — (1) extracted the loot-table roll into one shared method used by
  both creature-death loot and the boss-vehicle loot reaction; (2) added weighted destruction loot
  for destroyed buildings/props; (3) upgraded auto-loot from a logging stub into real cargo delivery
  (create → register in server cargo → deliver via add-item packet) with merge-on-loot stacking;
  (4) removed a duplicate world-loot create that caused an area-of-effect map crash.
- **`Entities/SpawnPoint.cs`** — rewrote spawning from **one-creature-per-point** to **authentic
  per-slot counts + respawn**: every slot fills to a random target between its lower/upper bounds,
  positions scatter within the point's radius, deaths are tracked, and respawn refills the deficit
  on the point's respawn timer (respawn time is milliseconds; a −1 value means never respawn).
  Enhancement tier is selected from the spawn point's signed level-offset.
- **`EntityTemplates/SpawnPointTemplate.cs`** — folds the terrain-height offset into the spawn Y.
- **`Entities/Creature.cs`** — added enhancement state (elite flag, treasure rolls, attribute bonuses,
  spawn-slot tag), an `ApplyEnhancement(...)` that sets enhanced level/HP/attributes, and a death
  hook that notifies the owning spawn point to schedule respawn.
- **`TNL/Ghost/GhostCreature.cs`** — the elite flag on the creature ghost wire is now real (was
  hardcoded false), so enhanced elites/champions replicate their elite state.

### New features
- ✅ **`EntityTemplates/CreatureEnhancement.cs` (new)** — the creature enhancement-tier model
  (HP %, combat/perception/skill adjustments, treasure rolls, level adjust, name; elite when the
  level-adjust is in the champion band). Loaded from world data, cached, and selected by tier at
  spawn — wired end-to-end from spawn → apply → elite ghost flag → damage inputs. Fixes an earlier
  sentinel misread that produced level-255 "mutant" NPCs.
- ✅ **`Managers/SpawnManager.cs` (new)** — a singleton owning its own timer, ticked from the main
  server loop, that drives respawn refills. Multiple deaths at one point collapse into a single
  scheduled refill.
- ✅ **`Database/World/Models/LootWeightEntry.cs` (new)** — the destroyed-object → weighted-drop
  table backing destruction loot.
- ✅ **`Packets/Sector/GiveXPPacket.cs` / `GiveCreditsPacket.cs` (new)** — reward grants, wired to
  mission turn-in.
- ✅ **`Packets/Sector/ProgressBarPacket.cs` (new)** — the channel/progress-bar packet for
  timed use-item objectives.
- 🟡 **`Packets/Sector/StuntCompletePacket.cs` (new)** — client→server stunt report; parsed for a
  diagnostic coordinate log only, no reward/gameplay effect.

### WIP
- 🟡 **Treasure rolls** — elites store extra-loot-roll counts but the loot manager doesn't multi-roll
  on them yet (they only loot better indirectly via higher level).
- ⛔ **Enhancement skill-rank bonus** unwired (blocked on the incomplete skill system).
- 🟡 **Elite name prefix** ("Tough"/"Elite"/…) not sent to the client — cosmetic only.
- ⛔ **Creature death animation** not implemented — the server broadcasts destroy with a placeholder
  chat notice; the creature just vanishes.
- ⛔ **Template-based spawn slots** are still skipped (parsed but not populated).
- 🟡 **Killer-less equipment loot** is ground-spawned but not pickable when the killer can't be
  resolved.
- ⛔ **Activation-range + patrol/aggro/chase AI** still ignored — creatures spawn and fight but have
  no movement AI.
- 🧪 **The v262–v264 spawn/enhancement/respawn changes are not fully live-tested** — enhancement-tier
  correctness, full-density counts, and respawn timing need in-game confirmation; full density is a
  flagged perf/ghost-load watch item.

---

## 5. World: Reactions, Triggers & Asset Loading

The trigger/reaction/logic-variable engine — largely a stub upstream — is now a working
server-side system that drives gates, invincibility, faction changes, missions and loot.

### Edits
- **`Entities/Reaction.cs`** — massive expansion of the reaction dispatch and handlers. Real
  server logic now wired for: Activate-cascade, make/clear-invincible, set-faction-from-variable,
  variable-set, give-mission, reveal-pre-placed-object (no duplicate create), and loot-table roll.
  Delete now drops only the server copy (removed a heap-corruption band-aid). A large block of
  client-cosmetic reaction types is explicitly listed to fall through as harmless no-ops instead of
  hitting the "unhandled reaction" error.
- **`Entities/Trigger.cs`** — added fire-count tracking; a player-driven vehicle now satisfies
  Players *or* Vehicles target-types; condition evaluation is real (resolves the activator's logic
  variables and compares them) instead of the upstream hardcoded pass-through.
- **`Managers/TriggerManager.cs`** — added the whole delay/count/remote-fire infrastructure absent
  upstream: activation-count caps, deferred (delayed) reaction fires that re-check their conditions
  at fire time (so self-pulsing conditional triggers stop once their condition flips), an on-death
  trigger path, and a variable-changed re-evaluation path for remote conditional triggers.
- **`Map/SectorMap.cs`** — added on-load invincibility application, the authentic per-player
  on-load mission-grant fire, a cascade cycle-guard (stops infinite Activate→trigger recursion),
  logic-state / group-reaction send helpers, and the tutorial sector-hash prime machinery.
- **`Packets/Sector/GroupReactionCallPacket.cs`** — root-cause fix for boost-pad/global-activator
  reactions: the activator is now encoded so the client selects the correct lookup table. Upstream
  only worked for local activators by luck; every global-object reaction (including the player's own
  vehicle) missed.
- **`Packets/Sector/LogicStateChangePacket.cs`** — constructor now defaults the type field upstream
  left unset.
- **`Managers/Asset/MapDataLoader.cs`** — added a small, documented map-data override hook. Single
  deviation: one tutorial airlock door's open-delay is bumped so dawdling players don't get sealed in.
- **`Managers/Asset/GLMLoader.cs`** — added deduplicated enumeration of all archive file names
  (feeds the crumble-mesh index).
- **`Managers/Asset/WorldDBLoader.cs`** — loads the destruction loot-weights table at init.
- **`Managers/Asset/WadXmlWorldDataLoader.cs`** — added world-data loaders for the creature
  enhancement tiers and the loot-weights table.
- **`Managers/AssetManager.cs`** — added world/asset accessors: crumble-mesh index, mission +
  objective + skill lookups, cached creature enhancements, and loot-weights.

### New features
- 🟡 **`Structures/LogicVariableStore.cs` (new)** — per-character logic-variable runtime (the
  foundation that makes trigger conditions and logic gates actually work). Evaluates constant/flag
  vars plus "has completed / has active mission / has active objective" queries. Other computed
  variable types currently fall back to the stored value.
- ⛔ **`Packets/Sector/RequestObjectPacket.cs` (new)** — read-only parser that moves the previously
  "unhandled" client object-request opcode out of the error bucket. Does not yet send a response
  (see WIP).

### WIP
- 🧪 **Boost pad** — the current handler is a temporary diagnostic re-enabling the client-side impulse
  forward with a corrected scope flag; the prior skill-effect workaround is commented out. Boost
  remains unresolved (the impulse is inert on the fixed-kinematic own-car, and the speed cap has no
  server write path).
- ⛔ **Request-object response** — the request is parsed and logged but nothing is sent back, so the
  client keeps retrying; the correct response payload was never confirmed.
- 🟡 **On-load player-mission firing wired for HUMAN only** — the authentic per-player on-load grant
  is currently invoked only from the tutorial (human) path; mutant and biomek don't fire it yet, and
  obsolete prime/fan-out scaffolding is kept pending removal.
- 🟡 **On-load invincibility uses a flag heuristic** rather than the exact designated-trigger source
  — live-confirmed working but acknowledged as upgradeable.
- 🟡 **Variable-set-random** is routed to plain variable-set as a placeholder (random ranges not
  modeled).
- 🟡 **Logic variable store** only computes a few variable types; others fall back to the stored value.

---

## 6. Character, Vehicle, DB, Servers & Infra

Persistent character stats, GM chat commands, vehicle create/stats wire format, DB provider
flexibility, and logging/boot infrastructure.

### Edits
- **`Database/Auth/AuthContext.cs`, `World/WorldContext.cs`, `Char/CharContext.cs`** — all three DB
  contexts now auto-select SQLite vs. MySQL from the connection string instead of hardcoding MySQL.
  `CharContext` additionally: adds the `CharacterStats` set; runs an idempotent `CREATE TABLE IF NOT
  EXISTS character_stats` on every boot (the ORM's create-if-missing doesn't add new tables to an
  existing DB); and bumps the object-id floor so newly minted character/vehicle/module ids can never
  collide with ids baked into map data.
- **`Entities/Character.cs`** — persistent character stats: a stats block loaded-or-created on load,
  level persistence, a full stats-snapshot packet builder, and stat save. Also sets the current
  vehicle's faction after load (fixes own-character self-cone-fire).
- **`Managers/ChatManager.cs`** — GM/stat command overhaul (706 → ~1095 lines). Every stat command
  now mutates the **persistent** stat block, saves, and sends a **full** snapshot (upstream sent a
  partial packet that clobbered every unset field). New commands: help listing, set-all-attributes,
  item search, loot-any-item, and a set of RE/debug commands (boost levers, pad dump, cone test,
  coords, nearby, gate open/destroy, unequip, damage with kill-objective crediting).
- **`Managers/CharacterSelectionManager.cs`** — character delete converted from soft-delete to a
  true hard delete (owned object rows removed via DB cascade + explicit exploration cleanup), plus a
  boot-time orphan purge (wrapped so it can never block boot).
- **`TNL/Ghost/GhostVehicle.cs`** — vehicle-stats wire fixes: driving modifiers now write real
  vehicle properties instead of hardcoded values; wheel-set mask null-guarded (a reaction-spawned
  vehicle may have none); melee-weapon mask fixed (was checking the rear slot); HUD power/max-heat
  now sourced from the equipped power plant instead of hardcoded 100/0.
- **`TNL/Ghost/GhostCharacter.cs`** — replaced a scope-query stub with a real body that skips the
  player's own char/vehicle so they aren't double-scoped.
- **`TNL/TNLConnection.cs`** — refactored packet send into a build/send/capture split feeding a
  per-connection outgoing-packet logger; added the "scope-after-physics-guard" machinery that fixed
  own-car stat meters + spurious lost-connection warnings.
- **`TNL/TNLConnection.Global.cs`** — journal-open now also pushes convoy info + the mission-list
  factory packet and nudges a journal sync.
- **`Global/Program.cs`, `Launcher/Program.cs`, `Sector/Program.cs`** — boot wiring: apply logger
  config, derive the data/log/dump directories from the char-DB connection string, log a build-tag
  start line, and run the orphan purge after DB ensure-created.
- **`Sector/Network/SectorServer.cs`** — the main server tick now also advances the trigger manager
  and the spawn (respawn) manager each frame.
- **`Constants/GameOpcode.cs`** — mission-dialog opcode remap (dialog opener vs. client→server
  OK/accept) and documented the mission-update delta opcode.

### New features
- ✅ **Persistent character stats** — `character_stats` table + a stat block on the character,
  driving levels, attributes, HP/heat/power derivation, and the GM stat commands. (Backed by the
  `CharacterStats` model.)
- ✅ **GM / diagnostic chat-command system** — `/gmhelp` lists them; includes real gameplay commands
  (xp/level/currency/attributes/loot/find-item) and RE/debug tooling.
- ✅ **Per-connection network logging + packet-dump infrastructure** — outgoing-packet capture and
  packet-dump directory derived at boot.

### WIP
- 🟡 **Stat/character persistence** works, but note the broader **inventory/quest persistence gaps**
  called out in sections 2 and 3 (cargo, equip, and quest state are still session-only).
- 🧹 **Debug/RE chat commands and network-burst logging** are development tooling; the ping-timeout
  window is widened for debugging and should be restored before any production use.

---

## About this document

This is the feature-level companion to the diff against the floppypancakes4u reference. Deeper
reverse-engineering detail (client internals, offsets, opcodes-by-address) intentionally stays in
the private notes, not here.
