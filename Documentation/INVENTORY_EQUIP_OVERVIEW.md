# AutoCore — Inventory & Equip/Unequip System

A technical overview of how the server-side inventory, cargo grid, and equip/unequip flow are implemented. Everything below is the **server implementation** plus the **on-the-wire protocol** the client speaks.

---

## Architecture

The server is **authoritative and in-memory**. Each vehicle owns the source of truth — a cargo grid plus a set of typed equip slots — and the client UI is a mirror driven entirely by response packets. There is no client-trusted inventory state; every grab, move, equip, and unequip is a request the server validates and answers. The wire formats were worked out by reverse-engineering the client's protocol, so the packets carry the exact byte layouts the client expects.

---

## Data model

**Cargo grid** (`Inventory/CargoGrid.cs`, held on `Vehicle.Cargo` — the grid lives on the *vehicle*, not the character):

- Geometry matches the client UI: **6 columns × 13 rows per page**, with page count taken from the chassis's inventory-slot count.
- Items are stored as `item → (col,row)` of their **top-left** cell. Each item has a footprint (`InvSizeX/Y` from its clonebase), and placement is an **AABB overlap test** against every other item — so multi-cell items and no-overlap packing work.
- Items are keyed by **coid** (`FindByCoid`). Core ops: `TryFindFreeSlot` (row-major first-free), `Place`, `TryMove` (atomic, ignores self, never drops the item out of the grid on a failed move), `PlaceAuto`, `Remove`.

**Equip slots** are typed properties on `Vehicle`: `Armor, PowerPlant, WheelSet, WeaponFront/Turret/Rear/Melee, Ornament, RaceItem, Hazard` (Hazard = the shield-inverter). An `EquipSlot` enum drives lookups. Weapons route to front/turret/rear by a **bitmask on the weapon's flags** (front `0x02`, rear `0x04`, turret `0x10`). `FindItemByCoid` searches cargo first, then every slot.

---

## Item lifecycle & delivery (server → client)

Items are created on the client by **typed Create packets** keyed by CBID — the client builds the full item (model, stats, icon) from its own data using that CBID:

| Opcode | Packet | For |
|---|---|---|
| `0x2012` | CreateSimpleObject | generic item / ground loot |
| `0x201C` | CreateWeapon | weapon module |
| `0x2060` | CreateArmor | armor module |
| `0x2018` | CreatePowerPlant | powerplant |
| `0x201B` | CreateWheelSet | wheelset |
| `0x2047` | **InventoryAddItem** | claim a created item into the cargo grid |

**Cargo delivery** (`LootManager.AutoLootItem`) is a strict sequence:

1. Allocate a coid and **register the item in the server cargo grid first** (`PlaceAuto`) — this keeps server and client in sync so later grab/equip/drop can resolve the coid.
2. Send the typed **Create** packet (registers the entity).
3. Send **InventoryAddItem (`0x2047`)** to claim it into the grid — the **client auto-places** it (no grid x/y is sent). One wire quirk: a flag at the add-item packet's tail **must be non-zero or the client silently ignores the add**. Cargo items are **global-scoped** (the add-item path looks them up in the client's global entity list).

**Ground loot vs cargo loot** (`RequiresAutoLoot`): equipment auto-delivers to cargo; plain items spawn on the ground. Ground loot (`SpawnLootItem`) is **local-scoped**, added to the map, and broadcast as a single CreateSimpleObject — **with no networked ghost**. That last point is load-bearing: a *second* create for the same coid produces a duplicate-create access violation on the client (this bit us hard on area-of-effect kills that drop lots of loot at once). Picking a ground item up (`ItemPickup 0x2055`) delivers a fresh **global** copy into cargo and destroys the ground copy — they're deliberately two different objects.

---

## Grab / drop / move

- **Grab (`0x2034 → 0x2035`)** is **cursor-only**: it attaches the item to the client's cursor and does *not* mutate the grid or unequip anything. The response tells the client whether the item came from an equip slot or from cargo. Cursor state (`_cursorItemCoid`) is tracked on the connection.
- **Drop / move (`0x2036 → 0x2037`)**: the **client pre-resolves the target cell** and the server honors that (col,row). Three branches: **hardpoint-equip** (cargo → slot), **unequip-to-cargo** (slot → grid cell), and **cargo → cargo move**. There's an important safety net: the server **never** answers a drop with `Success=0` while the client is still holding the item on the cursor — that would make the client *destroy* it. Instead it re-acknowledges the item's current cell (or re-equips it). Split-stacking is not implemented (counts are always 1).

---

## Equip / unequip round-trip

**RMB equip (`0x203C`)**: the request carries only the item coid — **the server infers the slot** (from the item's last-equipped slot, then its reference identity, then its type/flags). `Vehicle.EquipModule` then: assigns the typed slot property, removes the item from cargo, **swaps the previously-equipped module back into cargo**, records the last-equipped slot, recomputes stats, and marks the vehicle's networked state dirty. The response has two load-bearing fields learned from client behavior: the "owner" field **must be the vehicle's coid** (the client resolves the active vehicle from it; a character coid there fails), and the swapped item **must be flagged "from cargo"** or it vanishes client-side.

**Unequip (`0x203E`)** is the mirror: request carries the item + a target cell, `Vehicle.UnequipToCargo` places it and clears the slot.

**Validation is slot↔type only.** Items carry required level / combat / perception / tech / theory, and those *are* sent to the client, but the server does **not** enforce them at equip time — the client gates them. (Noted as a gap below.)

### Round-trip at a glance

```
Client 0x203C { itemCoid }
  → FindItemByCoid → infer slot (last-slot → identity → type/flags)
  → reserve a cargo cell for the current occupant (the swap target)
  → Vehicle.EquipModule:
        assign typed slot property
        remove item from cargo
        swap previously-equipped module back into cargo
        set LastEquippedSlot
        ComputeAndSetMaxHitPoints()
        mark networked state dirty (stat mask + slot module mask)
Server 0x203C { itemCoid, owner = VEHICLE coid, swapped @ cell, swapped = "from cargo" }
  → next network tick streams the new module + HP / power / heat
Unequip is the mirror via 0x203E / UnequipToCargo.
```

---

## Stat recomputation

Equip/unequip both call `ComputeAndSetMaxHitPoints()` and then flag the vehicle's networked state dirty (a stat mask + the per-slot module mask). **The new stats are pushed through the normal replication/ghost update, not a dedicated stat packet** — the next network tick serializes the changed module plus HP/power/heat. The HP formula (armor + rating-sum + class/level tables) is implemented, but the **armor-HP and chassis-HP contributions are currently 0** (not yet mapped), and **shield values are hardcoded** (max 100). Weapon damage is computed independently in the combat path from the weapon's own data — it isn't derived from a recomputed vehicle stat block.

---

## Persistence — **session-only** (the big caveat)

- The vehicle's **equip-slot coids are loaded from the DB on login** (the `vehicle` table has a column per slot), but **nothing writes them back** after an equip/unequip.
- There is **no cargo/inventory table at all** — the grid is purely in-memory, and delivered loot is minted with runtime coids that are never inserted into the DB.
- **Net effect:** field-acquired loot and any equip/unequip/rearrangement **revert on relog.** Only the starting loadout — seeded once at character creation — survives. Wiring persistence (a cargo table + write-back on mutation) is the main outstanding piece.

---

## Known gaps

- **No inventory/equip persistence** (above) — the headline gap.
- **Equip requirements not server-enforced** — level/stat gates are client-side only.
- **HP formula incomplete** — armor and chassis HP bonuses are stubbed to 0; shield stats hardcoded.
- **Item factory coverage** — only armor/weapon/powerplant/wheelset/item can be delivered to cargo; gadgets, tinkering kits, accessories, race items, and ornaments can't yet.
- **Stacking / split-stacks unimplemented**, and several inventory opcodes (bulk cargo sync, use-item, destroy-item, sort) are defined but not handled.

---

## Opcode catalog (inventory / loot)

| Opcode | Dir | Name | Purpose |
|---|---|---|---|
| `0x2012` | S→C | CreateSimpleObject | create item entity (cargo or ground) |
| `0x2018 / 201B / 201C / 2060` | S→C | Create PowerPlant / WheelSet / Weapon / Armor | create an equipment-module entity |
| `0x2034` | C→S | InventoryGrab | pick item to cursor |
| `0x2035` | S→C | InventoryGrabResponse | ack grab (attach to cursor) |
| `0x2036` | C→S | InventoryDrop | drop / move / hardpoint-equip |
| `0x2037` | S→C | InventoryDropResponse | ack placement / move |
| `0x203C` | C↔S | InventoryEquip (+ response) | equip from cargo (RMB) |
| `0x203E` | C↔S | InventoryUnequip (+ response) | unequip to cargo (RMB) |
| `0x2047` | S→C | InventoryAddItem | claim a created item into the cargo grid |
| `0x2055` | C→S | ItemPickup | ground pickup → deliver to cargo |
| `0x2038 / 203A` | C→S | InventoryGrabMM / DropMM | split-stack grab/drop *(unimplemented)* |
| `0x2040 / 2045 / 2049 / 204A` | — | CargoSendAll / UseItem / DestroyItem / Sort | *(defined, not handled)* |
