namespace AutoCore.Game.Managers;

using System.Collections.Generic;
using System.Linq;
using AutoCore.Database.World.Models;
using AutoCore.Game.CloneBases;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Packets;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Utils;
using AutoCore.Utils.Memory;

/// <summary>
/// Manages procedural loot generation based on loot tables from wad.xml.
/// </summary>
public class LootManager : Singleton<LootManager>
{
    private readonly Random _random = new();

    // Item index: (ItemType, Rarity) -> List of (CBID, RequiredLevel)
    private Dictionary<(CloneBaseObjectType type, short rarity), List<GeneratableItem>> _itemIndex;
    private bool _initialized;

    private class GeneratableItem
    {
        public int CBID { get; set; }
        public short RequiredLevel { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// Initializes the loot manager by building the item index.
    /// Call this after AssetManager.LoadAllData() completes.
    /// </summary>
    public void Initialize()
    {
        if (_initialized)
            return;

        BuildItemIndex();
        LogLootStatistics();
        _initialized = true;
    }

    private void BuildItemIndex()
    {
        _itemIndex = new Dictionary<(CloneBaseObjectType type, short rarity), List<GeneratableItem>>();

        var allCloneBases = AssetManager.Instance.GetAllCloneBases();

        foreach (var kvp in allCloneBases)
        {
            var cbid = kvp.Key;
            var cloneBase = kvp.Value;

            // Only include items that are generatable
            if (cloneBase.CloneBaseSpecific.IsGeneratable != 1)
                continue;

            // Only include item types that can drop as loot
            var type = cloneBase.Type;
            if (!IsLootableType(type))
                continue;

            // Get rarity and level from the appropriate specific data
            short rarity = 0;
            short requiredLevel = 0;

            if (cloneBase is CloneBaseObject cloneBaseObject)
            {
                rarity = cloneBaseObject.SimpleObjectSpecific.ItemRarity;
                requiredLevel = cloneBaseObject.SimpleObjectSpecific.RequiredLevel;
            }

            var key = (type, rarity);
            if (!_itemIndex.ContainsKey(key))
                _itemIndex[key] = new List<GeneratableItem>();

            _itemIndex[key].Add(new GeneratableItem
            {
                CBID = cbid,
                RequiredLevel = requiredLevel,
                Name = cloneBase.CloneBaseSpecific.UniqueName
            });
        }

        Logger.WriteLog(LogType.Initialize, $"LootManager: Built item index with {_itemIndex.Count} type/rarity combinations");
    }

    private bool IsLootableType(CloneBaseObjectType type)
    {
        return type switch
        {
            CloneBaseObjectType.Weapon => true,
            CloneBaseObjectType.Armor => true,
            CloneBaseObjectType.PowerPlant => true,
            CloneBaseObjectType.WheelSet => true,
            CloneBaseObjectType.Vehicle => true,
            CloneBaseObjectType.Gadget => true,
            CloneBaseObjectType.TinkeringKit => true,
            CloneBaseObjectType.Accessory => true,
            CloneBaseObjectType.RaceItem => true,
            CloneBaseObjectType.Ornament => true,
            CloneBaseObjectType.Item => true,
            _ => false
        };
    }

    /// <summary>
    /// Determines if an item type requires auto-loot (direct to inventory) vs ground spawn.
    /// Equipment types (armor, weapons, etc.) cannot be picked up from the ground by the client,
    /// so they must be auto-looted directly to the player's inventory.
    /// </summary>
    public bool RequiresAutoLoot(int cbid)
    {
        var cloneBase = AssetManager.Instance.GetCloneBase(cbid);
        if (cloneBase == null)
            return false;

        return cloneBase.Type switch
        {
            // Equipment types require auto-loot - client doesn't allow ground pickup
            CloneBaseObjectType.Weapon => true,
            CloneBaseObjectType.Armor => true,
            CloneBaseObjectType.PowerPlant => true,
            CloneBaseObjectType.WheelSet => true,
            CloneBaseObjectType.Gadget => true,
            CloneBaseObjectType.TinkeringKit => true,
            CloneBaseObjectType.Accessory => true,
            CloneBaseObjectType.RaceItem => true,
            CloneBaseObjectType.Ornament => true,
            CloneBaseObjectType.Vehicle => true,
            // Item types can be picked up from ground
            CloneBaseObjectType.Item => false,
            _ => false
        };
    }

    private void LogLootStatistics()
    {
        var lootTables = AssetManager.Instance.GetAllLootTables().ToList();
        Logger.WriteLog(LogType.Initialize, $"LootManager: Loaded {lootTables.Count} loot tables");

        // Log item index statistics
        var totalItems = _itemIndex.Values.Sum(list => list.Count);
        Logger.WriteLog(LogType.Initialize, $"LootManager: {totalItems} generatable items indexed");

        // Log items by type
        var byType = _itemIndex.GroupBy(kvp => kvp.Key.type)
            .Select(g => new { Type = g.Key, Count = g.Sum(kvp => kvp.Value.Count) })
            .OrderByDescending(x => x.Count);

        foreach (var entry in byType)
        {
            Logger.WriteLog(LogType.Initialize, $"  {entry.Type}: {entry.Count} items");
        }

        // Log sample loot tables
        foreach (var table in lootTables.Take(5))
        {
            Logger.WriteLog(LogType.Initialize, $"  Loot Table {table.Id} ({table.Name}): DropChance={table.DropChance:P1}, Rolls={table.LootRolls}");
        }
    }

    /// <summary>
    /// Generates loot for a creature when it dies using procedural generation.
    /// </summary>
    public List<int> GenerateLoot(Creature creature)
    {
        if (creature.CloneBaseObject is not CloneBaseCreature creatureCloneBase)
            return new List<int>();

        var creatureSpecific = creatureCloneBase.CreatureSpecific;
        return GenerateLootFromTable(creatureSpecific.LootTableId, creature.Level, creature.ObjectId.Coid);
    }

    /// <summary>
    /// Rolls procedural loot from an arbitrary tLootTable id at a given character level. Shared by
    /// creature-death loot (<see cref="GenerateLoot"/>) and the RollFromLootTable reaction (case 0x51,
    /// used by boss-tier Vehicles which - unlike Creatures - have no CreatureSpecific.LootTableId of
    /// their own, e.g. the "BiomekOperative_droploot" reaction, gv1=8="R1-R2 Vehicle Boss").
    /// </summary>
    public List<int> GenerateLootFromTable(int lootTableId, byte level, long sourceCoid)
    {
        var lootItems = new List<int>();

        if (!_initialized)
        {
            Logger.WriteLog(LogType.Error, "LootManager.GenerateLootFromTable: LootManager not initialized!");
            return lootItems;
        }

        var lootTable = AssetManager.Instance.GetLootTable(lootTableId);
        if (lootTable == null)
        {
            Logger.WriteLog(LogType.Debug, $"LootManager.GenerateLootFromTable: No loot table {lootTableId} found for source {sourceCoid}");
            return lootItems;
        }

        for (int roll = 0; roll < lootTable.LootRolls; roll++)
        {
            var item = GenerateSingleItem(lootTable, level);
            if (item.HasValue)
            {
                lootItems.Add(item.Value);
                Logger.WriteLog(LogType.Debug, $"LootManager.GenerateLootFromTable: Generated item CBID {item.Value} for source {sourceCoid}");
            }
        }

        if (lootItems.Count > 0)
        {
            Logger.WriteLog(LogType.Debug, $"LootManager.GenerateLootFromTable: Generated {lootItems.Count} items for source {sourceCoid} from loot table {lootTableId} ({lootTable.Name})");
        }

        return lootItems;
    }

    private int? GenerateSingleItem(LootTable lootTable, byte creatureLevel)
    {
        // Step 1: Roll item type
        var itemType = RollItemType(lootTable);
        if (itemType == null)
            return null;

        // Step 2: Roll rarity
        var rarity = RollRarity(lootTable);

        // Step 3: Calculate target level range
        var (minLevel, maxLevel) = CalculateLevelRange(lootTable, creatureLevel);

        // Step 4: Find matching item
        var item = FindGeneratableItem(itemType.Value, rarity, minLevel, maxLevel);
        if (item == null)
        {
            // Try with lower rarity if no item found
            for (short fallbackRarity = (short)(rarity - 1); fallbackRarity >= 0; fallbackRarity--)
            {
                item = FindGeneratableItem(itemType.Value, fallbackRarity, minLevel, maxLevel);
                if (item != null)
                    break;
            }
        }

        if (item == null)
        {
            Logger.WriteLog(LogType.Debug, $"LootManager: No item found for type={itemType}, rarity={rarity}, level={minLevel}-{maxLevel}");
            return null;
        }

        Logger.WriteLog(LogType.Debug, $"LootManager: Generated item CBID {item.CBID} ({item.Name}), type={itemType}, rarity={rarity}, level={item.RequiredLevel}");
        return item.CBID;
    }

    private CloneBaseObjectType? RollItemType(LootTable lootTable)
    {
        var totalWeight = lootTable.GetTotalItemTypeWeight();
        if (totalWeight <= 0)
            return null;

        var roll = _random.Next(totalWeight);
        var cumulative = 0;

        if ((cumulative += lootTable.ChanceWeapon) > roll) return CloneBaseObjectType.Weapon;
        if ((cumulative += lootTable.ChanceArmor) > roll) return CloneBaseObjectType.Armor;
        if ((cumulative += lootTable.ChancePowerPlant) > roll) return CloneBaseObjectType.PowerPlant;
        if ((cumulative += lootTable.ChanceWheelSet) > roll) return CloneBaseObjectType.WheelSet;
        if ((cumulative += lootTable.ChanceVehicle) > roll) return CloneBaseObjectType.Vehicle;
        if ((cumulative += lootTable.ChanceGadget) > roll) return CloneBaseObjectType.Gadget;
        if ((cumulative += lootTable.ChanceTinkeringKit) > roll) return CloneBaseObjectType.TinkeringKit;
        if ((cumulative += lootTable.ChanceAccessory) > roll) return CloneBaseObjectType.Accessory;
        if ((cumulative += lootTable.ChanceRaceItem) > roll) return CloneBaseObjectType.RaceItem;
        if ((cumulative += lootTable.ChanceOrnament) > roll) return CloneBaseObjectType.Ornament;
        if ((cumulative += lootTable.ChanceOther) > roll) return CloneBaseObjectType.Item;

        return CloneBaseObjectType.Item; // Fallback
    }

    private short RollRarity(LootTable lootTable)
    {
        var totalWeight = lootTable.GetTotalRarityWeight();
        if (totalWeight <= 0)
            return 0;

        var roll = _random.Next(totalWeight);
        var cumulative = 0;

        for (short rarity = 0; rarity <= 8; rarity++)
        {
            cumulative += lootTable.GetRarityChance(rarity);
            if (cumulative > roll)
                return rarity;
        }

        return 0; // Fallback to common
    }

    private (short minLevel, short maxLevel) CalculateLevelRange(LootTable lootTable, byte creatureLevel)
    {
        // Calculate level offset based on loot table parameters
        var levelOffset = (short)(creatureLevel * lootTable.DropLevelOffset);
        levelOffset = Math.Min(levelOffset, lootTable.MaxLevelOffset);

        var minLevel = (short)Math.Max(1, creatureLevel - levelOffset);
        var maxLevel = (short)(creatureLevel + levelOffset);

        return (minLevel, maxLevel);
    }

    private GeneratableItem FindGeneratableItem(CloneBaseObjectType type, short rarity, short minLevel, short maxLevel)
    {
        var key = (type, rarity);
        if (!_itemIndex.TryGetValue(key, out var items) || items.Count == 0)
            return null;

        // Filter by level range
        var eligibleItems = items.Where(i => i.RequiredLevel >= minLevel && i.RequiredLevel <= maxLevel).ToList();

        // If no items in level range, expand search to all items of this type/rarity
        if (eligibleItems.Count == 0)
            eligibleItems = items;

        if (eligibleItems.Count == 0)
            return null;

        // Random selection
        return eligibleItems[_random.Next(eligibleItems.Count)];
    }

    /// <summary>
    /// Rolls the authentic destruction loot for a destroyed world object using wad.xml's tLootWeights
    /// (CBIDDestroyed -> weighted CBIDLoot list). Returns the dropped item CBID, or null if this
    /// destroyed CBID has no defined drop-weight entries or the roll picks nothing.
    /// </summary>
    public int? RollDestructionLoot(int cbidDestroyed)
    {
        var entries = AssetManager.Instance.GetLootWeights(cbidDestroyed);
        if (entries.Count == 0)
            return null;

        var totalWeight = entries.Sum(e => e.Weight);
        if (totalWeight <= 0)
            return null;

        var roll = _random.Next(totalWeight);
        var cumulative = 0;
        foreach (var entry in entries)
        {
            cumulative += entry.Weight;
            if (roll < cumulative)
                return entry.CBIDLoot;
        }

        return null;
    }

    /// <summary>
    /// Auto-loots an item directly to a player's inventory.
    /// Used for equipment types (armor, weapons, etc.) that the client doesn't allow ground pickup for.
    /// </summary>
    public bool AutoLootItem(int cbid, Character character)
    {
        var conn = character?.OwningConnection;
        if (conn == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.AutoLootItem: Cannot deliver item {cbid} - character or connection is null");
            return false;
        }

        var cloneBase = AssetManager.Instance.GetCloneBase(cbid);
        if (cloneBase == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.AutoLootItem: CloneBase not found for CBID {cbid}");
            return false;
        }

        var vehicle = character.CurrentVehicle;

        // MERGE-ON-LOOT (H-5): the client auto-merges same-CBID stackables into ONE object with a quantity
        // (DoItemPickup @0x945540 deletes the incoming coid and bumps the existing stack). If the server kept
        // N separate objects, the extra cells become phantoms the client shows empty — and dropping a module
        // onto one triggers a swap with a coid the client no longer has, DESTROYING the module. So mirror the
        // client: if a same-CBID stack with room already exists in cargo, bump it (server Quantity +
        // InventoryAddItem FlagA=1 -> client AddInventoryItemCount) instead of creating a separate object.
        // Stackable per the client's GetIsStackable @0x513e70: bit 0x40 in the clonebase flags. Confirmed via
        // STACKDIAG — the stackable gland has Flags=0x0041 (bit 0x40 set); the non-stackable launcher has
        // Flags=0x0001 (no bit 0x40). Our parsed StackSize field reads 0 (it is NOT the client's max-stack
        // @+0x4ba), so use the documented client default cap of 200 (normal-play stacks are far below any cap).
        var cbo = cloneBase as CloneBaseObject;
        var isStackable = cbo != null && (cbo.SimpleObjectSpecific.Flags & 0x40) != 0;
        if (isStackable && vehicle?.Cargo != null)
        {
            // Cap at the item's real max, mirroring the client's CanAddQuantity @0x0040abf0: max = the ushort at
            // clonebase-specific +0x4ba; if that field is 0 the client DEFAULTS to 200 (money/type-4 -> 999999).
            // Our parsed StackSize is that field (0 for glands -> the 200 default, matching the client). Merge
            // into a same-CBID stack that still has ROOM; when the stack is full, fall through to deliver a NEW
            // object (flagA=0), which the client ALSO caps via CanAddQuantity on that path -> both start a new
            // stack at the same max (authentic + consistent). v249 merged only via the no-max flagA=1 path,
            // which grew one unbounded stack — consistent but wrong.
            int stackMax = cbo.SimpleObjectSpecific.StackSize > 0 ? cbo.SimpleObjectSpecific.StackSize : 200;
            var existing = vehicle.Cargo.Items.Keys.FirstOrDefault(it => it.CBID == cbid && it.Quantity < stackMax);
            if (existing != null)
            {
                existing.Quantity += 1;
                conn.SendGamePacket(new InventoryAddItemPacket
                {
                    ItemCoid = existing.ObjectId.Coid,
                    Count = 1,
                    FlagA = 1, // != 0 + coid already in cargo -> client merges via AddInventoryItemCount
                    FlagB = 1,
                }, skipOpcode: true);
                Logger.WriteLog(LogType.Debug,
                    $"LootManager.AutoLootItem: MERGED CBID {cbid} into stack COID {existing.ObjectId.Coid} (qty {existing.Quantity}/{stackMax})");
                return true;
            }
        }

        // Create the appropriate create packet based on item type (equipment carries module specifics).
        CreateSimpleObjectPacket createPacket = cloneBase.Type switch
        {
            CloneBaseObjectType.Armor => new CreateArmorPacket(),
            CloneBaseObjectType.Weapon => new CreateWeaponPacket(),
            CloneBaseObjectType.PowerPlant => new CreatePowerPlantPacket(),
            CloneBaseObjectType.WheelSet => new CreateWheelSetPacket(),
            _ => new CreateSimpleObjectPacket()
        };

        var item = ClonedObjectBase.AllocateNewObjectFromCBID(cbid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.AutoLootItem: Unable to create item {cbid}");
            return false;
        }

        // GLOBAL coid: the 0x2047 add-item handler resolves the item in the client GLOBAL entity list
        // (LookupByCoid hardcodes global=1), and CreateSimpleObject registers the item by its TFID. So the
        // item MUST be created global=true for the subsequent 0x2047 to find it. (Pending live confirm — see
        // the queued loot-pickup RE; the local/global hash is the trap that bit the unequip work v107-v110.)
        var map = character.Map;
        long assignedCoid = map != null ? map.LocalCoidCounter++ : -1;
        item.SetCoid(assignedCoid, true);
        item.LoadCloneBase(cbid);

        if (item is not SimpleObject simpleObject)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.AutoLootItem: item {cbid} is not a SimpleObject ({item.GetType().Name}) - cannot deliver");
            return false;
        }

        // Register the item in the SERVER-side vehicle cargo BEFORE sending, so subsequent grab/equip/drop
        // resolve it by COID (Vehicle.FindItemByCoid -> Cargo.FindByCoid). Without this the delivered item is
        // a client-only ghost and every interaction fails "not found on vehicle" (the v199 "duds" bug).
        // PlaceAuto mirrors the client's first-free auto-placement on 0x2047, keeping the two grids in sync.
        if (vehicle?.Cargo == null || !vehicle.Cargo.PlaceAuto(simpleObject))
        {
            Logger.WriteLog(LogType.Error, $"LootManager.AutoLootItem: no cargo space (or no vehicle) for CBID {cbid} - not delivered");
            return false;
        }

        simpleObject.WriteToPacket(createPacket);
        createPacket.IsInInventory = true;
        createPacket.IsBound = false;
        createPacket.IsIdentified = true;

        // Delivery sequence (RE'd + QA'd @0x8151a0): CreateSimpleObject registers the entity; InventoryAddItem
        // (0x2047, flagB MUST be !=0 or the client no-ops; flagA=0 => new placement) claims it into the cargo
        // grid, where the client auto-places it (FindItemPlacement -> CVOGInventory_AddItem).
        conn.SendGamePacket(createPacket);
        conn.SendGamePacket(new InventoryAddItemPacket { ItemCoid = assignedCoid, Count = 1, FlagA = 0, FlagB = 1 }, skipOpcode: true);

        var itemName = cloneBase.CloneBaseSpecific.UniqueName;
        Logger.WriteLog(LogType.Debug, $"LootManager.AutoLootItem: Delivered {itemName} (CBID {cbid}, COID {assignedCoid}) to {character.Name}'s cargo (Create+0x2047)");
        return true;
    }

    /// <summary>
    /// v306: grants a MISSION/QUEST item (e.g. mission 3979's GPS Unit CBID 20045) into the player's inventory.
    /// The client routes it to the "Mission" tab of the I window automatically by the item's clonebase object
    /// class (def+0x38==4, client CDlgInvMission @0x8bd250) — so we set NO flag: PossibleMissionItem MUST stay
    /// false (obj+0x17c bit19 is a delivery-COUNT exclusion, not the tab filter — setting it would make a
    /// RequireItemToComplete turn-in never enable). Unlike cargo loot it does NOT take a cargo grid cell (quest
    /// items shouldn't clutter cargo / fail when full); it's tracked by coid for TakeItemAtEnd removal. Item is
    /// created GLOBAL so the 0x2047 add-item handler (global LookupByCoid) resolves it. Returns the coid, or -1.
    /// </summary>
    public long GrantMissionItem(int cbid, Character character)
    {
        var conn = character?.OwningConnection;
        var map = character?.Map;
        if (conn == null || map == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.GrantMissionItem: cbid {cbid} - character/connection/map null");
            return -1;
        }

        var cloneBase = AssetManager.Instance.GetCloneBase(cbid);
        if (cloneBase == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.GrantMissionItem: CloneBase not found for CBID {cbid}");
            return -1;
        }

        CreateSimpleObjectPacket createPacket = cloneBase.Type switch
        {
            CloneBaseObjectType.Armor => new CreateArmorPacket(),
            CloneBaseObjectType.Weapon => new CreateWeaponPacket(),
            CloneBaseObjectType.PowerPlant => new CreatePowerPlantPacket(),
            CloneBaseObjectType.WheelSet => new CreateWheelSetPacket(),
            _ => new CreateSimpleObjectPacket()
        };

        var item = ClonedObjectBase.AllocateNewObjectFromCBID(cbid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.GrantMissionItem: unable to create item {cbid}");
            return -1;
        }

        var assignedCoid = map.LocalCoidCounter++;
        item.SetCoid(assignedCoid, true); // GLOBAL — the 0x2047 handler resolves the item in the global list
        item.LoadCloneBase(cbid);

        if (item is not SimpleObject simpleObject)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.GrantMissionItem: item {cbid} is not a SimpleObject ({item.GetType().Name})");
            return -1;
        }

        simpleObject.WriteToPacket(createPacket);
        createPacket.IsInInventory = true;
        createPacket.IsBound = false;
        createPacket.IsIdentified = true;
        // PossibleMissionItem stays false (see summary) — tab routing is the clonebase class, not this flag.

        conn.SendGamePacket(createPacket);
        conn.SendGamePacket(new InventoryAddItemPacket { ItemCoid = assignedCoid, Count = 1, FlagA = 0, FlagB = 1 }, skipOpcode: true);

        Logger.WriteLog(LogType.Debug,
            $"LootManager.GrantMissionItem: mission item {cloneBase.CloneBaseSpecific.UniqueName} (CBID {cbid}, COID {assignedCoid}) to {character.Name}'s Mission tab");
        return assignedCoid;
    }

    /// <summary>
    /// Spawns a loot item at the specified position and broadcasts it to all players in the map.
    /// </summary>
    public void SpawnLootItem(int cbid, Vector3 position, Quaternion rotation, SectorMap map)
    {
        if (map == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.SpawnLootItem: Cannot spawn loot item {cbid} - map is null");
            return;
        }

        // Create the item using AllocateNewObjectFromCBID
        var item = ClonedObjectBase.AllocateNewObjectFromCBID(cbid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.SpawnLootItem: Unable to create item {cbid}");
            return;
        }

        // Set up the item
        var assignedCoid = map.LocalCoidCounter++;
        item.SetCoid(assignedCoid, false);
        item.LoadCloneBase(cbid);
        item.Position = position;
        item.Rotation = rotation;
        item.Faction = -1; // Loot items are neutral
        item.SetMap(map);
        // NO CreateGhost — this was THE nuke/AoE crash. SpawnLootItem already broadcasts a
        // CreateSimpleObject for the loot (BroadcastPacketToMap, below). CreateGhost broadcasts a SECOND
        // create for the SAME coid, so the client receives a DUPLICATE CreateObject for an object it just
        // made -> AV in GhostObject::recreateForExisting @client 0x5b0eff (the map-707 "tunnel-explosion"
        // crash). The identical trap is documented + avoided in Reaction.cs (v91's CreateGhost was that
        // regression), and the working cargo path (AutoLootItem) also creates items via CreateSimpleObject
        // with NO ghost. World loot is a static ground pickup (resolved by coid, no per-frame networking),
        // so it needs no ghost. This — not coid collision or destroy volume — was the real duplicate.

        // Verify the item was added to the map
        var verifyItem = map.GetObjectByCoid(assignedCoid);
        if (verifyItem == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.SpawnLootItem: Item with COID {assignedCoid} was not found in map after SetMap! This is a critical error.");
            return;
        }

        // For loot items, always use CreateSimpleObjectPacket so they can be picked up
        // The client only recognizes CreateSimpleObject opcode items as pickable from the ground
        // Even though armor/weapons have their own packet types, loot items must use CreateSimpleObject
        CreateSimpleObjectPacket createPacket = null;

        if (item is SimpleObject simpleObject)
        {
            createPacket = new CreateSimpleObjectPacket();
            simpleObject.WriteToPacket(createPacket);
        }
        else
        {
            Logger.WriteLog(LogType.Error, $"LootManager.SpawnLootItem: Item {item.GetType().Name} for CBID {cbid} is not a SimpleObject");
            item.SetMap(null);
            return;
        }

        if (createPacket == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.SpawnLootItem: Failed to create packet for item {cbid}");
            item.SetMap(null);
            return;
        }

        // Loot items should be pickupable (not bound)
        createPacket.IsBound = false;

        // Broadcast to all players in the map
        BroadcastPacketToMap(map, createPacket);

        var itemName = AssetManager.Instance.GetCloneBase(cbid)?.CloneBaseSpecific.UniqueName ?? "Unknown";
        Logger.WriteLog(LogType.Debug, $"LootManager.SpawnLootItem: Spawned {itemName} (CBID {cbid}, COID {assignedCoid}) at {position}");
    }

    /// <summary>
    /// v300 reward picker: creates a mission-reward CANDIDATE item as a sector clone-object registered in the
    /// client's object list — so the mission-complete "Select a Reward" picker (CDlgNPC::SetItems @0x8aa760)
    /// can Fetch it by coid — but flagged PossibleMissionItem (client obj+0x17c bit2) so the client does NOT
    /// render it as world loot / ground pickup. Sent ONLY to the owning player (no broadcast, no ghost — the
    /// SpawnLootItem double-create trap). Returns the assigned coid (nonzero low, high=0), or -1 on failure.
    /// </summary>
    public long CreateRewardCandidate(int cbid, Character character)
    {
        var conn = character?.OwningConnection;
        var map = character?.Map;
        if (conn == null || map == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.CreateRewardCandidate: cbid {cbid} - character/connection/map null");
            return -1;
        }

        var item = ClonedObjectBase.AllocateNewObjectFromCBID(cbid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.CreateRewardCandidate: unable to create item {cbid}");
            return -1;
        }

        var assignedCoid = map.LocalCoidCounter++;
        item.SetCoid(assignedCoid, false);
        item.LoadCloneBase(cbid);
        item.Position = character.Position;
        item.Rotation = Quaternion.Default;
        item.Faction = -1;
        item.SetMap(map);

        if (item is not SimpleObject simpleObject)
        {
            Logger.WriteLog(LogType.Error, $"LootManager.CreateRewardCandidate: item {cbid} is not a SimpleObject ({item.GetType().Name})");
            item.SetMap(null);
            return -1;
        }

        // CreateSimpleObject (not the type-specific packets) mirrors SpawnLootItem: the base fields register the
        // object into the client sector clone list (the hash SetItems' Fetch @DAT_00d1b644+0xe4e8 queries); the
        // icon/name resolve from the clonebase by cbid. PossibleMissionItem=true is the single flag that makes it
        // a reward candidate (Fetchable) instead of world loot.
        var createPacket = new CreateSimpleObjectPacket();
        simpleObject.WriteToPacket(createPacket);
        // v304: CoidStore is the client's reward-picker Fetch KEY. SimpleObject.WriteToPacket hardcodes it to
        // -1, so the reward candidate was registered as coid -1 while the 0x206D reward slot carried the item's
        // real coid -> CDlgNPC::SetItems Fetch @0x4bae70 (matches obj+0x160/+0x164 = CoidStore) missed -> empty
        // "Select A Reward" field + the client's mission-has-rewards gate softlocked "Complete". Set it so the
        // registered key == the coid we wire into the 0x206D slot ({coid.low, 0}).
        createPacket.CoidStore = assignedCoid;
        createPacket.PossibleMissionItem = true;
        createPacket.IsInInventory = false;
        createPacket.IsBound = false;

        conn.SendGamePacket(createPacket);

        Logger.WriteLog(LogType.Debug,
            $"LootManager.CreateRewardCandidate: reward candidate cbid={cbid} coid={assignedCoid} for {character.Name}");
        return assignedCoid;
    }

    private void BroadcastPacketToMap(SectorMap map, BasePacket packet)
    {
        if (map == null || packet == null)
            return;

        var charactersInMap = map.Objects.Values
            .OfType<Character>()
            .Where(c => c.OwningConnection != null)
            .ToList();

        foreach (var character in charactersInMap)
        {
            try
            {
                character.OwningConnection.SendGamePacket(packet);
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"LootManager.BroadcastPacketToMap: Failed to send packet to character {character.Name}: {ex.Message}");
            }
        }
    }
}
