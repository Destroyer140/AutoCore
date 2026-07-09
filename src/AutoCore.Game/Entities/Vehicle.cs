using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AutoCore.Game.Entities;

using AutoCore.Database.Char;
using AutoCore.Database.Char.Models;
using AutoCore.Game.CloneBases;
using AutoCore.Game.CloneBases.Specifics;
using AutoCore.Game.Constants;
using AutoCore.Game.Inventory;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Utils;

public class Vehicle : SimpleObject
{
    #region Properties
    #region Database Vehicle Data
    private VehicleData DBData { get; set; }
    public string Name => DBData.Name;
    public uint PrimaryColor => DBData.PrimaryColor;
    public uint SecondaryColor => DBData.SecondaryColor;
    public byte Trim => DBData.Trim;
    #endregion

    public Armor Armor { get; private set; }
    public PowerPlant PowerPlant { get; private set; }
    public SimpleObject Ornament { get; private set; }
    public SimpleObject RaceItem { get; private set; }
    /// <summary>Hazard-mode shield inverter (client clonebase type Vehicle @0xE, paperdoll slot 0xD).
    /// Stored in the same DB column as RaceItem; split on load by clonebase type.</summary>
    public SimpleObject Hazard { get; private set; }
    public Weapon WeaponMelee { get; private set; }
    public Weapon WeaponFront { get; private set; }
    public Weapon WeaponTurret { get; private set; }
    public Weapon WeaponRear { get; private set; }
    public WheelSet WheelSet { get; private set; }

    /// <summary>Server-side cargo grid (inventory/equip system Step 1). Sized from the chassis InventorySlots.</summary>
    public CargoGrid Cargo { get; private set; }

    /// <summary>Read the module currently in an equip slot (null if empty / not modeled server-side yet).
    /// Ignition has no server field yet.</summary>
    public SimpleObject GetEquipped(EquipSlot slot) => slot switch
    {
        EquipSlot.Armor => Armor,
        EquipSlot.PowerPlant => PowerPlant,
        EquipSlot.WheelSet => WheelSet,
        EquipSlot.WeaponFront => WeaponFront,
        EquipSlot.WeaponTurret => WeaponTurret,
        EquipSlot.WeaponRear => WeaponRear,
        EquipSlot.WeaponMelee => WeaponMelee,
        EquipSlot.Ornament => Ornament,
        EquipSlot.RaceItem => RaceItem,
        EquipSlot.Hazard => Hazard,
        _ => null, // Ignition not modeled server-side yet
    };

    /// <summary>Find an item (cargo first, then any equipped module) by COID. Used by the grab/drop/equip
    /// handlers. Requires items to carry COIDs (modules currently may not — surfaces in Step 3 testing).</summary>
    public SimpleObject FindItemByCoid(long coid)
    {
        var cargoItem = Cargo?.FindByCoid(coid);
        if (cargoItem != null)
            return cargoItem;

        foreach (EquipSlot slot in System.Enum.GetValues(typeof(EquipSlot)))
        {
            var module = GetEquipped(slot);
            if (module != null && module.ObjectId?.Coid == coid)
                return module;
        }

        return null;
    }

    /// <summary>Resolve the vehicle hardpoint for a cargo module (mirrors client equip-by-item-type).</summary>
    public EquipSlot? InferEquipSlot(SimpleObject module)
    {
        if (module == null)
            return null;

        if (module.LastEquippedSlot != null)
            return module.LastEquippedSlot;

        if (ReferenceEquals(module, Ornament))
            return EquipSlot.Ornament;
        if (ReferenceEquals(module, RaceItem))
            return EquipSlot.RaceItem;
        if (ReferenceEquals(module, Hazard))
            return EquipSlot.Hazard;

        if (module.CloneBaseObject?.Type == CloneBaseObjectType.Vehicle)
            return EquipSlot.Hazard;

        if (module is Armor)
            return EquipSlot.Armor;
        if (module is PowerPlant)
            return EquipSlot.PowerPlant;
        if (module is WheelSet)
            return EquipSlot.WheelSet;
        if (module is Weapon weapon)
            return InferWeaponSlot(weapon);

        return null;
    }

    private static EquipSlot InferWeaponSlot(Weapon weapon)
    {
        // Mount hardpoint from WeaponSpecific.Flags bitmask (RE + item-data verified 2026-07-05):
        //   front = 0x02, rear = 0x04, turret = 0x10.
        // TurretSize is a SIZE class (front weapons also have TurretSize>0), NOT the mount — the old
        // `TurretSize > 0` check mis-routed FRONT weapons (e.g. the Thumper, flags 0x83) into the turret slot.
        var flags = weapon.CloneBaseWeapon?.WeaponSpecific.Flags ?? 0;
        if ((flags & 0x10) != 0) return EquipSlot.WeaponTurret;
        if ((flags & 0x02) != 0) return EquipSlot.WeaponFront;
        if ((flags & 0x04) != 0) return EquipSlot.WeaponRear;

        // No mount bit (unexpected data) — fall back to the old size-based guess.
        return weapon.CloneBaseWeapon != null && weapon.CloneBaseWeapon.WeaponSpecific.TurretSize > 0
            ? EquipSlot.WeaponTurret
            : EquipSlot.WeaponFront;
    }

    /// <summary>Which equip slot a module currently occupies (null if not equipped).</summary>
    public EquipSlot? FindEquippedSlot(SimpleObject module)
    {
        if (module == null)
            return null;

        foreach (EquipSlot slot in System.Enum.GetValues(typeof(EquipSlot)))
            if (GetEquipped(slot) == module)
                return slot;

        return null;
    }

    private void ClearSlot(EquipSlot slot)
    {
        switch (slot)
        {
            case EquipSlot.Armor: Armor = null; break;
            case EquipSlot.PowerPlant: PowerPlant = null; break;
            case EquipSlot.WheelSet: WheelSet = null; break;
            case EquipSlot.WeaponFront: WeaponFront = null; break;
            case EquipSlot.WeaponTurret: WeaponTurret = null; break;
            case EquipSlot.WeaponRear: WeaponRear = null; break;
            case EquipSlot.WeaponMelee: WeaponMelee = null; break;
            case EquipSlot.Ornament: Ornament = null; break;
            case EquipSlot.RaceItem: RaceItem = null; break;
            case EquipSlot.Hazard: Hazard = null; break;
        }
    }

    /// <summary>GhostVehicle dirty mask for re-sending a slot's module (0 = covered by the stat masks).</summary>
    private static ulong ModuleMask(EquipSlot slot) => slot switch
    {
        EquipSlot.Armor => GhostVehicle.ChangeArmor,
        EquipSlot.WheelSet => GhostVehicle.WheelSetMask,
        EquipSlot.WeaponFront => GhostVehicle.FrontWeaponMask,
        EquipSlot.WeaponTurret => GhostVehicle.TurretWeaponMask,
        EquipSlot.WeaponRear => GhostVehicle.RearWeaponMask,
        EquipSlot.WeaponMelee => GhostVehicle.MeleeWeaponMask,
        EquipSlot.Ornament => GhostVehicle.OrnamentMask,
        _ => 0, // PowerPlant/RaceItem have no dedicated slot mask; stat masks carry the effect
    };

    private const ulong StatsReSendMask =
        GhostObject.HealthMask | GhostObject.HealthMaxMask |
        GhostVehicle.PowerMask | GhostVehicle.HeatMask |
        GhostVehicle.ShieldMask | GhostVehicle.ShieldMaxMask;

    /// <summary>Unequip a currently-equipped module into the cargo grid and push the changes to the client
    /// (clears the slot, recomputes stats, re-sends HP/power/heat/shield + the module slot live). Returns
    /// false if the module isn't equipped or won't fit in cargo.</summary>
    public bool UnequipToCargo(SimpleObject module, int col, int row, bool allowAutoPlace = false)
    {
        var slot = FindEquippedSlot(module);
        if (slot == null || Cargo == null)
            return false;

        if (!Cargo.Place(module, col, row) && !(allowAutoPlace && Cargo.PlaceAuto(module)))
            return false;

        module.LastEquippedSlot = slot.Value;
        ClearSlot(slot.Value);
        ComputeAndSetMaxHitPoints();
        Ghost?.SetMaskBits(StatsReSendMask | ModuleMask(slot.Value));
        return true;
    }

    /// <summary>Equip a module into a slot. If there is already an item in that slot, it is swapped out.
    /// Returns the swapped item (if any), or null. The swapped item is automatically placed in cargo
    /// at the specified position if possible, otherwise at any free slot.</summary>
    public SimpleObject EquipModule(SimpleObject module, EquipSlot slot, int swappedX = 0, int swappedY = 0)
    {
        if (module == null || !CanEquipInSlot(module, slot))
            return null;

        var swappedItem = GetEquipped(slot);

        // No-op guard: the module is ALREADY equipped in this exact slot (e.g. grab an equipped weapon and
        // drop it back onto its own hardpoint). Without this, the swap logic below would "swap the module
        // with itself" -> place it into cargo while it stays in the slot => the item exists in BOTH cargo and
        // the hardpoint (the ghost/dupe bug). Leave it equipped, nothing to swap.
        if (ReferenceEquals(swappedItem, module))
            return null;

        // If the module is currently equipped in a DIFFERENT slot, clear that slot first so it can never be
        // referenced by two hardpoints at once.
        var currentSlot = FindEquippedSlot(module);
        if (currentSlot != null && currentSlot.Value != slot)
            ClearSlot(currentSlot.Value);

        var wasInCargo = Cargo != null && Cargo.Contains(module);

        switch (slot)
        {
            case EquipSlot.Armor: Armor = (Armor)module; break;
            case EquipSlot.PowerPlant: PowerPlant = (PowerPlant)module; break;
            case EquipSlot.WheelSet: WheelSet = (WheelSet)module; break;
            case EquipSlot.WeaponFront: WeaponFront = (Weapon)module; break;
            case EquipSlot.WeaponTurret: WeaponTurret = (Weapon)module; break;
            case EquipSlot.WeaponRear: WeaponRear = (Weapon)module; break;
            case EquipSlot.WeaponMelee: WeaponMelee = (Weapon)module; break;
            case EquipSlot.Ornament: Ornament = module; break;
            case EquipSlot.RaceItem: RaceItem = module; break;
            case EquipSlot.Hazard: Hazard = module; break;
            default: return null;
        }

        if (wasInCargo)
            Cargo.Remove(module);

        module.LastEquippedSlot = slot;

        // Place swapped item in cargo if it exists
        if (swappedItem != null && Cargo != null)
        {
            if (!Cargo.Place(swappedItem, swappedX, swappedY))
            {
                Cargo.PlaceAuto(swappedItem);
            }
        }

        ComputeAndSetMaxHitPoints();
        Ghost?.SetMaskBits(StatsReSendMask | ModuleMask(slot));
        return swappedItem;
    }

    private static bool CanEquipInSlot(SimpleObject module, EquipSlot slot) => slot switch
    {
        EquipSlot.Armor => module is Armor,
        EquipSlot.PowerPlant => module is PowerPlant,
        EquipSlot.WheelSet => module is WheelSet,
        EquipSlot.WeaponFront or EquipSlot.WeaponTurret or EquipSlot.WeaponRear or EquipSlot.WeaponMelee => module is Weapon,
        EquipSlot.Ornament or EquipSlot.RaceItem => module is SimpleObject,
        EquipSlot.Hazard => module.CloneBaseObject?.Type == CloneBaseObjectType.Vehicle,
        _ => false,
    };

    public Vector3 Velocity { get; private set; }
    public Vector3 AngularVelocity { get; private set; }
    public Vector3 TargetPosition { get; private set; }
    public float Acceleration { get; set; }
    public float Steering { get; set; }
    public float WantedTurretDirection { get; set; }
    public byte Firing { get; set; }
    public VehicleMovedFlags VehicleFlags { get; set; }

    // --- Driving-model modifiers (GhostVehicle initial-update block) ---
    // The client applies these to the OWN car's KINEMATIC driving model — the same path that governs
    // the km/h meter / top speed (vehicle template rlAbsoluteTopSpeed@+0x174, rlSpeedLimiter@+0x170),
    // which is DISTINCT from the physics-velocity impulse path that the booster reaction (case 0x18)
    // uses and that reads zero for the own car. Default 1.0 = unchanged; the ghost only emits a field
    // when it differs from 1.0 (matches the client's "!= 1.0f" flag). >1.0 SpeedAdd = faster driving.
    // VERIFIED (live v153): the client applies SpeedAdd to the OWN car as an engine-power/acceleration
    // multiplier (>1.0 = faster accel / more grunt, NOT higher top speed) in CVOGVehicle_ApplyDrivingModifiers
    // @0x00589e60 (physics brake/AVD channels; it does NOT feed powerplant torque). Baseline 1.0 - reserved
    // for boosts/enhancements once a DYNAMIC delivery path exists (modifiers are spawn-only, read only in the
    // initial branch of GhostVehicle_unpackUpdate @0x005f7720 - no incremental mask re-reads them).
    public float SpeedAdd { get; set; } = 1.0f;
    public float BrakesMaxTorqueFrontMultiplier { get; set; } = 1.0f;
    public float BrakesMaxTorqueRearAdjustMultiplier { get; set; } = 1.0f;
    public float SteeringMaxAngleMultiplier { get; set; } = 1.0f;
    public float SteeringFullSpeedLimitMultiplier { get; set; } = 1.0f;
    public float AVDCollisionSpinDampeningMultiplier { get; set; } = 1.0f;
    public float AVDNormalSpinDampeningMultiplier { get; set; } = 1.0f;

    // Server-side combat state (very lightweight)
    private long _lastFireMsFront;
    private long _lastFireMsTurret;
    private long _lastFireMsRear;

    // Debug cone-fire overrides (set via /conetest) — force spray/arc/range on the CURRENT weapon so
    // the cone can be exercised without a real spray/AoE weapon. 0 = use the weapon clonebase value.
    public int DebugConeSpray;
    public float DebugConeArcRad;
    public float DebugConeRange;

    // Chat-based combat feedback (this is NOT the "floating combat text"; it's the combat log/chat channel)
    // We'll experiment with multiple ChatTypes to see what the client renders differently.
    private static readonly Dictionary<long, long> _lastCombatMsgByAttackerMs = new();

    private static void TrySendCombatMessage(Character? attacker, string message, ChatType chatType = ChatType.CombatMessage_Regular)
    {
        try
        {
            var conn = attacker?.OwningConnection;
            if (conn == null)
                return;

            // Simple rate limit per attacker to avoid flooding client chat.
            var now = Environment.TickCount64;
            var key = attacker?.ObjectId.Coid ?? 0;
            if (key != 0)
            {
                if (_lastCombatMsgByAttackerMs.TryGetValue(key, out var last) && now - last < 200)
                    return;
                _lastCombatMsgByAttackerMs[key] = now;
            }

            var msgLen = (short)(Encoding.UTF8.GetByteCount(message) + 1); // include null terminator
            conn.SendGamePacket(new BroadcastPacket
            {
                ChatType = chatType,
                SenderCoid = (ulong)(attacker?.ObjectId.Coid ?? 0),
                IsGM = false,
                Sender = "Combat",
                MessageLength = msgLen,
                Message = message
            });

        }
        catch
        {
            // never let chat break combat loop
        }
    }

    private static void TrySendCombatHitProbe(Character? attacker, int actualDamage)
    {
        // Send minimal strings in different chat channels so we can see which UI the client uses.
        // (If none become "floating text", then floating text likely requires a different opcode/packet than Broadcast.)
        TrySendCombatMessage(attacker, actualDamage.ToString(), ChatType.CombatMessage_Regular);
        TrySendCombatMessage(attacker, actualDamage.ToString(), ChatType.CombatMessage_Health);
    }

    private static void TrySendCombatMissProbe(Character? attacker)
    {
        TrySendCombatMessage(attacker, "Miss", ChatType.CombatMessage_LowImportance);
        TrySendCombatMessage(attacker, "Miss", ChatType.CombatMessage_Regular);
    }
    #endregion

    public Vehicle()
        : base(GraphicsObjectType.GraphicsPhysics)
    {
    }

    public override Vehicle GetAsVehicle() => this;

    public override bool LoadFromDB(CharContext context, long coid, bool isInCharacterSelection = false)
    {
        SetCoid(coid, true);

        DBData = context.Vehicles.Include(v => v.SimpleObjectBase).FirstOrDefault(v => v.Coid == coid);

        if (DBData == null)
            return false;

        LoadCloneBase(DBData.SimpleObjectBase.CBID);

        Position = new(DBData.PositionX, DBData.PositionY, DBData.PositionZ);
        Rotation = new(DBData.RotationX, DBData.RotationY, DBData.RotationZ, DBData.RotationW);
        HP = MaxHP = CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;

        WheelSet = new WheelSet();
        if (!WheelSet.LoadFromDB(context, DBData.Wheelset))
        {
            return false;
        }

        if (DBData.MeleeWeapon != 0)
        {
            WeaponMelee = new Weapon();
            if (!WeaponMelee.LoadFromDB(context, DBData.MeleeWeapon))
            {
                return false;
            }
        }

        if (DBData.Front != 0)
        {
            WeaponFront = new Weapon();
            if (!WeaponFront.LoadFromDB(context, DBData.Front))
            {
                return false;
            }
        }

        if (DBData.Turret != 0)
        {
            WeaponTurret = new Weapon();
            if (!WeaponTurret.LoadFromDB(context, DBData.Turret))
            {
                return false;
            }
        }

        if (DBData.Rear != 0)
        {
            WeaponRear = new Weapon();
            if (!WeaponRear.LoadFromDB(context, DBData.Rear))
            {
                return false;
            }
        }

        // Skip loading other unnecessary stuff from the DB, if we are displaying this Vehicle in the character selection
        // TODO: or maybe just load/send everything always and no such workarounds are needed?
        if (isInCharacterSelection)
            return true;

        if (DBData.Armor != 0)
        {
            Armor = new Armor();
            if (!Armor.LoadFromDB(context, DBData.Armor))
            {
                return false;
            }
        }

        if (DBData.Ornament != 0)
        {
            Ornament = new SimpleObject(GraphicsObjectType.Graphics);
            if (!Ornament.LoadFromDB(context, DBData.Ornament))
            {
                return false;
            }
        }

        if (DBData.RaceItem != 0)
        {
            var module = new SimpleObject(GraphicsObjectType.Graphics);
            if (!module.LoadFromDB(context, DBData.RaceItem))
            {
                return false;
            }

            // Client @FUN_00862860: clonebase type Vehicle (0xE) → hazard slot 0xD; other types → race item slot.
            if (module.CloneBaseObject?.Type == CloneBaseObjectType.Vehicle)
                Hazard = module;
            else
                RaceItem = module;
        }

        if (DBData.PowerPlant != 0)
        {
            PowerPlant = new PowerPlant();
            if (!PowerPlant.LoadFromDB(context, DBData.PowerPlant))
            {
                return false;
            }
        }

        // Real max-HP: the chassis clonebase MaxHitPoint is ~1 (bare hull) which is why the client showed
        // 1/1. The real value is a level/race/class-scaled formula (client CVOGVehicle_ComputeMaxHitPoints).
        ComputeAndSetMaxHitPoints();

        // Inventory/equip Step 1: build the cargo grid sized from the chassis InventorySlots (6 x pages*13).
        var invSlots = (CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.InventorySlots ?? 1;
        Cargo = new CargoGrid(invSlots);

        return true;
    }

    // HP scaling tables read from the client formula CVOGVehicle_ComputeMaxHitPoints @0x005002d0
    // (constants from Ghidra DAT_009cd0a0/a8/b8, DAT_00a1330c; race off-rating from
    // CVOGVehicle_InitBaseOffenseDefenseFromRace @0x00521230). See vehicle-stats-subproject memory.
    private static readonly float[] HpPerLevelByRace = { 9.5f, 8.5f, 8.0f, 8.0f };
    private static readonly float[] HpClassMultByClass = { 1.0f, 1.1f, 1.2f, 2.0f };
    private static readonly int[] OffenseSecondaryByRace = { 18, 20, 10, 10 };
    private const float HpBaseConst = 60.0f;
    private const float HpRatingK = 3.0f;

    /// <summary>
    /// Replicates the client's vehicle max-HP computation (CVOGVehicle_ComputeMaxHitPoints @0x005002d0):
    /// maxHP = ceil( armorHP + ratingSum*3 + classMult[class]*(level*perLevelHP[race] + 60) + chassisBonus ),
    /// ratingSum = clamp(min(raceOffense + (level-1), 200), 1, 250). The chassis clonebase MaxHitPoint (~1)
    /// is NOT the HP pool. armorHP (armor runtime +0xb4) and chassisBonus (vehicle +0x1d8) are not yet
    /// mapped to AutoCore clonebase fields, so they are treated as 0 (additive refinements; the base
    /// formula already yields low-3-digit HP at low level, matching the retail strategy guide).
    /// </summary>
    public void ComputeAndSetMaxHitPoints()
    {
        var driver = Owner?.GetAsCharacter();
        if (driver?.CloneBaseObject == null)
            return; // no driver/clonebase yet -> keep the chassis fallback HP

        var charSpec = (driver.CloneBaseObject as CloneBaseCharacter)?.CharacterSpecific;
        var race = System.Math.Clamp((int)(charSpec?.Race ?? 0), 0, 3);
        var cls = System.Math.Clamp((int)(charSpec?.Class ?? 0), 0, 3);
        int level = driver.GetLevel();

        var fVar5 = level * HpPerLevelByRace[race] + HpBaseConst;
        var ratingSum = System.Math.Clamp(System.Math.Min(OffenseSecondaryByRace[race] + (level - 1), 200), 1, 250);
        var fVar6 = ratingSum * HpRatingK + HpClassMultByClass[cls] * fVar5;

        // TODO: armorHP = armor runtime +0xb4; chassisBonus = vehicle +0x1d8 (map to AutoCore clonebase fields).
        const float armorHpBonus = 0f;
        const float chassisBonus = 0f;

        var maxHp = (int)System.Math.Ceiling(armorHpBonus + fVar6 + chassisBonus);
        HP = MaxHP = System.Math.Max(1, maxHp);
    }

    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostVehicle();
        Ghost.SetParent(this);
    }

    public override void WriteToPacket(CreateSimpleObjectPacket packet)
    {
        base.WriteToPacket(packet);

        if (packet is CreateVehiclePacket vehiclePacket)
        {
            vehiclePacket.CoidCurrentOwner = DBData.CharacterCoid;
            // Retail/github baseline: -1 on sector spawn. Non -1 ties to EnterPoint COID and can block physics init.
            vehiclePacket.CoidSpawnOwner = -1;

            for (var i = 0; i < 8; ++i)
                vehiclePacket.Tricks[i] = -1;

            vehiclePacket.PrimaryColor = DBData.PrimaryColor;
            vehiclePacket.SecondaryColor = DBData.SecondaryColor;
            vehiclePacket.ArmorAdd = 0;
            vehiclePacket.PowerMaxAdd = 0;
            vehiclePacket.HeatMaxAdd = 0;
            vehiclePacket.CooldownAdd = 0;
            vehiclePacket.InventorySlots = 0;
            vehiclePacket.MaxWeightWeaponFront = 0.0f;
            vehiclePacket.MaxWeightWeaponTurret = 0.0f;
            vehiclePacket.MaxWeightWeaponRear = 0.0f;
            vehiclePacket.MaxWeightArmor = 0.0f;
            vehiclePacket.MaxWeightPowerPlant = 0.0f;
            vehiclePacket.SpeedAdd = 1.0f;
            vehiclePacket.BrakesMaxTorqueFrontMultiplier = 1.0f;
            vehiclePacket.BrakesMaxTorqueRearAdjustMultiplier = 1.0f;
            vehiclePacket.SteeringMaxAngleMultiplier = 1.0f;
            vehiclePacket.SteeringFullSpeedLimitMultiplier = 1.0f;
            vehiclePacket.AVDNormalSpinDampeningMultiplier = 1.0f;
            vehiclePacket.AVDCollisionSpinDampeningMultiplier = 1.0f;
            vehiclePacket.KMTravelled = 0.0f;
            vehiclePacket.IsTrailer = false;
            vehiclePacket.IsInventory = false;
            vehiclePacket.IsActive = Map != null && !Map.MapData.ContinentObject.IsTown;
            vehiclePacket.Trim = DBData.Trim;

            if (Ornament != null)
            {
                vehiclePacket.CreateOrnament = new CreateSimpleObjectPacket();
                Ornament.WriteToPacket(vehiclePacket.CreateOrnament);
            }

            if (Hazard != null)
            {
                vehiclePacket.CreateRaceItem = new CreateSimpleObjectPacket();
                Hazard.WriteToPacket(vehiclePacket.CreateRaceItem);
            }
            else if (RaceItem != null)
            {
                vehiclePacket.CreateRaceItem = new CreateSimpleObjectPacket();
                RaceItem.WriteToPacket(vehiclePacket.CreateRaceItem);
            }

            if (PowerPlant != null)
            {
                vehiclePacket.CreatePowerPlant = new CreatePowerPlantPacket();
                PowerPlant.WriteToPacket(vehiclePacket.CreatePowerPlant);
            }

            vehiclePacket.CreateWheelSet = new CreateWheelSetPacket();
            WheelSet.WriteToPacket(vehiclePacket.CreateWheelSet);

            if (Armor != null)
            {
                vehiclePacket.CreateArmor = new CreateArmorPacket();
                Armor.WriteToPacket(vehiclePacket.CreateArmor);
            }

            if (WeaponMelee != null)
            {
                vehiclePacket.CreateWeaponMelee = new CreateWeaponPacket();
                WeaponMelee.WriteToPacket(vehiclePacket.CreateWeaponMelee);
            }

            if (WeaponFront != null)
            {
                vehiclePacket.CreateWeapons[0] = new CreateWeaponPacket();
                WeaponFront.WriteToPacket(vehiclePacket.CreateWeapons[0]);
            }

            if (WeaponTurret != null)
            {
                vehiclePacket.CreateWeapons[1] = new CreateWeaponPacket();
                WeaponTurret.WriteToPacket(vehiclePacket.CreateWeapons[1]);
            }

            if (WeaponRear != null)
            {
                vehiclePacket.CreateWeapons[2] = new CreateWeaponPacket();
                WeaponRear.WriteToPacket(vehiclePacket.CreateWeapons[2]);
            }

            vehiclePacket.CurrentPathId = -1;
            vehiclePacket.ExtraPathId = 0;
            vehiclePacket.PatrolDistance = 0.0f;
            vehiclePacket.PathReversing = false;
            vehiclePacket.PathIsRoad = false;
            vehiclePacket.TemplateId = -1;
            vehiclePacket.MurdererCoid = -1L;
            vehiclePacket.WeaponsCBID[0] = WeaponFront?.CBID ?? -1;
            vehiclePacket.WeaponsCBID[1] = WeaponTurret?.CBID ?? -1;
            vehiclePacket.WeaponsCBID[2] = WeaponRear?.CBID ?? -1;
            vehiclePacket.Name = DBData.Name;

            // DIAG (vehicle-stats subproject): dump the SERVER-SIDE truth for the player vehicle so we can
            // tell whether the client's placeholder stats (1/1 HP, 0 energy, 100/100 shield) come from the
            // server not loading the clonebase/modules vs the client not applying them.
            var cbVeh = CloneBaseObject as CloneBaseVehicle;
            var ppSpec = (PowerPlant?.CloneBaseObject as CloneBasePowerPlant)?.PowerPlantSpecific;
            var drv = Owner?.GetAsCharacter();
            var drvSpec = (drv?.CloneBaseObject as CloneBaseCharacter)?.CharacterSpecific;
            Logger.WriteLog(LogType.Debug,
                "VEHDIAG name='{0}' coid={1} CBID={2} clonebase={3} chassisMaxHit={4} HP={5}/{6} armor={7}(cbid={8},hp={9},def={10}) pp={11}(pow={12},heat={13}) shieldFactor={14} invSlots={15} driver(race={16},class={17},lvl={18})",
                DBData.Name, ObjectId.Coid, CBID,
                CloneBaseObject == null ? "NULL" : "ok",
                CloneBaseObject?.SimpleObjectSpecific.MaxHitPoint,
                HP, MaxHP,
                Armor == null ? "none" : "yes", Armor?.CBID ?? -1,
                Armor?.CloneBaseObject?.SimpleObjectSpecific.MaxHitPoint,
                (Armor?.CloneBaseObject as CloneBaseArmor)?.ArmorSpecific.DefenseBonus,
                PowerPlant == null ? "none" : "yes",
                ppSpec?.PowerMaximum,
                ppSpec?.HeatMaximum,
                CloneBaseObject?.SimpleObjectSpecific.RaceShieldFactor,
                cbVeh?.VehicleSpecific.InventorySlots,
                drvSpec?.Race, drvSpec?.Class, drv?.GetLevel());
        }

        if (packet is CreateVehicleExtendedPacket extendedPacket)
        {
            // The client builds the cargo grid as 6 columns x (13 rows per page), where page count =
            // NumInventorySlots (GhidraMCP: CVOGVehicle_CreateCargoInventory -> Init(6, slots*13, slots),
            // clamped to >=1). Sending 0 (the old default) clamps it to a single 6x1 row, which can't
            // hold 2x2+ component/reward items. Send the vehicle clonebase's real InventorySlots.
            extendedPacket.NumInventorySlots =
                (short)((CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.InventorySlots ?? 0);

            Logger.WriteLog(LogType.Debug,
                "CreateVehicleExtended: NumInventorySlots={0} -> cargo grid 6x{1}",
                extendedPacket.NumInventorySlots,
                extendedPacket.NumInventorySlots * 13);
        }
    }

    public void EnterMap(SectorMap map, Vector3? position = null)
    {
        Position = position.Value;
        Rotation = Quaternion.Default;

        DBData.PositionX = Position.X;
        DBData.PositionY = Position.Y;
        DBData.PositionZ = Position.Z;
        DBData.RotationX = Rotation.X;
        DBData.RotationY = Rotation.Y;
        DBData.RotationZ = Rotation.Z;
        DBData.RotationW = Rotation.W;
    }

    public void HandleMovement(VehicleMovedPacket packet)
    {
        if (Ghost == null)
            return;

        if (packet.ObjectId != ObjectId)
            throw new Exception("WTF? Someone else moves me?");

        // Update position
        Position = packet.Location;
        Rotation = packet.Rotation;
        Velocity = packet.Velocity;
        AngularVelocity = packet.AngularVelocity;
        TargetPosition = packet.TargetPosition;
        Acceleration = packet.Acceleration;
        Steering = packet.Steering;
        WantedTurretDirection = packet.TurretDirection;
        VehicleFlags = packet.VehicleFlags;
        Firing = packet.Firing;


        var conn = Owner?.GetAsCharacter()?.OwningConnection as TNLConnection;
        if (conn == null || !conn.ShouldSuppressVehicleGhostMovement())
            Ghost.SetMaskBits(GhostObject.PositionMask);

        // Update target - check map first (for local NPCs/creatures), then ObjectManager (for global objects)
        if (Target != null)
        {
            if (packet.Target.Coid == -1)
            {
                Target = null;

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
            else if (packet.Target != Target.ObjectId)
            {
                // Try map first (handles local objects like NPCs/creatures)
                if (Map != null)
                    Target = Map.GetObject(packet.Target.Coid);
                
                // Fallback to ObjectManager (for global objects like players)
                if (Target == null)
                    Target = ObjectManager.Instance.GetObject(packet.Target);

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
        }
        else if (packet.Target.Coid != -1)
        {

            // Try map first (handles local objects like NPCs/creatures)
            // Use GetObjectByCoid which searches by COID regardless of Global flag
            if (Map != null)
            {
                Target = Map.GetObjectByCoid(packet.Target.Coid);
                
                // If not found, try the standard GetObject method
                if (Target == null)
                    Target = Map.GetObject(packet.Target.Coid);
            }
            
            // Fallback to ObjectManager (for global objects like players)
            if (Target == null)
                Target = ObjectManager.Instance.GetObject(packet.Target);


            Ghost.SetMaskBits(GhostObject.TargetMask);
        }

        ProcessCombatIfFiring();
    }

    // Called from both movement packets AND the server tick, so holding fire works even if VehicleMoved packets are sparse.
    public void ProcessCombatIfFiring()
    {
        if (Ghost == null)
            return;

        // Fire when the Firing bits are set. A hard Target is OPTIONAL — cone acquisition handles the
        // no-target case (fire into the turret's cone); an invalid hard target is filtered downstream.
        if (Firing > 0)
            ProcessCombatInternal();
    }

    private void ProcessCombatInternal()
    {
        if (Firing <= 0)
            return;

        var nowMs = Environment.TickCount64;
        var attackerLevel = Owner?.GetAsCreature()?.GetLevel() ?? 1;
        var attackerChar = Owner?.GetAsCharacter();
        var rng = new Random(unchecked((int)(nowMs ^ ObjectId.Coid)));

        // Fire EVERY armed slot this tick, each against its OWN cone — mirroring the client, which loops
        // slots 0..2 (SetWeaponsFiring @0x5021d0 / FireWeaponsPrimary @0x4f50d0) and fires each set bit
        // independently. The old code picked exactly ONE weapon via an if/else-if chain and aimed every
        // slot with the turret's rotating direction, so (a) the FRONT gun inherited the turret aim and
        // went dead whenever the turret pointed off-axis, and (b) the REAR gun never fired whenever a
        // lower-index slot (front/turret) was also held (Firing=0x05/0x07). See
        // data/combat_reverification_report.md areas 3 & 6. All slots accumulate into ONE DamagePacket
        // (single 0x2023 per tick) + one destroy queue. Firing bits: 1=front, 2=turret, 4=rear.
        var damagePacket = new DamagePacket { Attacker = ObjectId };
        var destroyQueue = new List<ClonedObjectBase>();
        // Whether ANY slot actually acquired a target this tick. Gates the "Miss" feedback so firing into
        // empty air (nothing hostile/destructible in any cone) stays silent instead of spamming a miss
        // every tick. Restores the pre-v252 early-return-on-no-targets behavior, now evaluated per slot.
        var anyEngaged = false;

        // Per-slot aim = a turret-relative offset added to the vehicle's world yaw (see AcquireFireTargets):
        //   FRONT  offset 0                    -> fixed vehicle-forward cone, NO turret contribution (item-3 fix)
        //   TURRET offset WantedTurretDirection -> the rotating turret lock
        //   REAR   offset PI                   -> fixed rearward cone (item-6 fix)
        // The single hard Target the client sends with 0x200A is the TURRET's lock, so only the turret
        // auto-includes it at index 0; front/rear draw their primary from their own fixed cone.
        TryFireSlot(0x01, WeaponFront, 0f, includeHardTarget: false, ref _lastFireMsFront);
        TryFireSlot(0x02, WeaponTurret, WantedTurretDirection, includeHardTarget: true, ref _lastFireMsTurret);
        TryFireSlot(0x04, WeaponRear, (float)System.Math.PI, includeHardTarget: false, ref _lastFireMsRear);

        if (damagePacket.Hits.Count > 0)
        {
            // Tuning diagnostic (v231 damage rewrite): firing mask + per-shot damage spread + crit count
            // so the live tuning pass is data-driven. Strip once the magnitudes are dialed in.
            var critCount = 0;
            foreach (var h in damagePacket.Hits) if (h.IsCrit) critCount++;
            Logger.WriteLog(LogType.Debug,
                "DMGCALC: firing=0x{0:X2} lvl={1} hits={2} dmg=[{3}] crits={4}",
                Firing, attackerLevel, damagePacket.Hits.Count,
                string.Join(",", damagePacket.Hits.ConvertAll(h => h.Damage)), critCount);

            TrySendCombatHitProbe(attackerChar, damagePacket.Hits[0].Damage);
            try { attackerChar?.OwningConnection?.SendGamePacket(damagePacket, skipOpcode: true); }
            catch { }
        }
        else if (anyEngaged)
        {
            // A target was in a cone but every roll missed -> real miss feedback. If nothing was engaged
            // (firing into empty air), send nothing — this is the fix for the no-target "Miss" spam.
            TrySendCombatMissProbe(attackerChar);
        }

        // Destroy killed world objects AFTER the damage packet so the client applies HP→0 first and runs
        // its own destruction (debris FX, matching a ram) rather than snapping the object out on a bare
        // DestroyObject that arrives before the damage.
        foreach (var obj in destroyQueue)
            try { attackerChar?.OwningConnection?.SendGamePacket(new DestroyObjectPacket(obj.ObjectId)); }
            catch { }

        // Fire one armed weapon slot into its OWN cone: cooldown-gate on the slot's own last-fire stamp,
        // acquire targets around this slot's aim, apply direct + explosion damage, and append the hits and
        // any kills to the shared packet + destroy queue. Slots are processed sequentially, so a target a
        // lower-index slot already killed is a corpse and gets filtered out of later slots' acquisition
        // (IsHostileFireTarget / the hard-Target guard reject corpses) — no double-processing of a kill.
        void TryFireSlot(byte bit, Weapon weapon, float aimOffset, bool includeHardTarget, ref long lastFireMs)
        {
            if ((Firing & bit) == 0 || weapon == null || weapon.CloneBaseWeapon == null)
                return;

            var weaponSpec = weapon.CloneBaseWeapon.WeaponSpecific;

            // Cooldown / rate-of-fire gating (per slot, against the slot's own last-fire stamp).
            var cooldownMs = weaponSpec.RechargeTime > 0 ? weaponSpec.RechargeTime : 500;
            if (nowMs - lastFireMs < cooldownMs)
                return;
            lastFireMs = nowMs;

            // Build this slot's fire set: (turret only) the hard Target plus any hostiles inside the
            // slot's cone. The client sends one TFID + aim dir (0x200A); the server re-derives cone hits.
            var targets = AcquireFireTargets(weaponSpec, aimOffset, includeHardTarget);
            if (targets.Count == 0)
                return;
            anyEngaged = true; // this slot had ≥1 target in cone/range -> a real damage check happened

            for (var i = 0; i < targets.Count; i++)
            {
                var tgt = targets[i];
                // AcquireFireTargets puts the primary at index 0 (full damage); the rest are secondary
                // cone/spray targets that take the OnFire distance falloff. The client (OnFire @0x56e000)
                // measures that falloff distance from the PRIMARY TARGET's impact point, not from the shooter
                // — so a secondary hugging the primary takes near-full damage however far downrange the
                // cluster is. (1.3 fix; mirrors the AoE splash path, which already measures from impact.)
                var isSprayTarget = i > 0;
                var dist = isSprayTarget ? targets[0].Position.Dist(tgt.Position) : 0f;
                var (dealt, isCrit) = FireWeaponAtTarget(
                    tgt, weaponSpec, attackerChar, attackerLevel, rng, destroyQueue, isSprayTarget, dist);
                if (dealt > 0)
                    damagePacket.Hits.Add((tgt.ObjectId, dealt, true, isCrit));
            }

            // --- Explosion / AoE splash (v232) ---
            // Explosive ordnance (WeaponSpecific.ExplosionRadius > 0 — rocket/missile launchers carry
            // 8-10) detonates at the impact point and damages EVERY hostile inside the blast radius, not
            // just the direct target. The blast is centered on the primary (targets[0] = the rocket's
            // impact) and excludes every target already hit directly, so the splash only adds NEW victims
            // (no double-hit). Splash runs through the same DamageCalculator path with distance falloff
            // measured from the blast center, and demolishable world objects in radius are caught too.
            if (weaponSpec.ExplosionRadius > 0f && targets.Count > 0)
            {
                var impact = targets[0].Position;
                var alreadyHit = new HashSet<ClonedObjectBase>(targets);
                var splashTargets = AcquireExplosionTargets(impact, weaponSpec.ExplosionRadius, alreadyHit);
                foreach (var splashTgt in splashTargets)
                {
                    var sdist = impact.Dist(splashTgt.Position);
                    var (sdealt, sCrit) = FireWeaponAtTarget(
                        splashTgt, weaponSpec, attackerChar, attackerLevel, rng, destroyQueue, true, sdist);
                    if (sdealt > 0)
                        damagePacket.Hits.Add((splashTgt.ObjectId, sdealt, true, sCrit));
                }
                // Tuning diagnostic (v232) — strip once blast magnitudes/falloff are dialed in live.
                if (splashTargets.Count > 0)
                    Logger.WriteLog(LogType.Debug,
                        "AOE: explosionRadius={0} impactCoid={1} splashTargets={2}",
                        weaponSpec.ExplosionRadius, targets[0].ObjectId.Coid, splashTargets.Count);
            }
        }
    }

    /// <summary>
    /// Acquire all valid fire targets for one weapon SLOT this shot: hostiles inside the slot's firing
    /// cone, plus (turret slot only, <paramref name="includeHardTarget"/>) the hard-selected
    /// <see cref="Target"/>. The cone axis is the vehicle's world yaw plus <paramref name="aimOffset"/>
    /// (a turret-relative angle): 0 = fixed vehicle-forward (front slot), WantedTurretDirection = the
    /// rotating turret (turret slot), PI = fixed rearward (rear slot). This per-slot aim is the item-3/6
    /// fix — previously every slot inherited the turret's rotating direction. ValidArc = cosine of the
    /// cone half-angle; RangeMax = reach; SprayTargets = max simultaneous hits.
    /// </summary>
    private List<ClonedObjectBase> AcquireFireTargets(WeaponSpecific weaponSpec, float aimOffset, bool includeHardTarget)
    {
        var result = new List<ClonedObjectBase>();
        // Debug overrides (/conetest) take precedence over the weapon clonebase values.
        var rangeMax = DebugConeRange > 0 ? DebugConeRange : (weaponSpec.RangeMax > 0 ? weaponSpec.RangeMax : 100f);
        var maxTargets = DebugConeSpray > 0 ? DebugConeSpray : (weaponSpec.SprayTargets > 0 ? (int)weaponSpec.SprayTargets : 1);
        // weaponSpec.ValidArc is stored as the COSINE of the cone half-angle (live-confirmed: 0.987 =
        // cos(9.25°) = an 18.5° full cone), so use it DIRECTLY as the dot-product threshold. /conetest
        // passes a half-angle in radians, so cos() that. (v176 wrongly treated ValidArc as an angle.)
        var hasCone = DebugConeArcRad > 0 || weaponSpec.ValidArc > 0;
        var cosArc = DebugConeArcRad > 0 ? (float)System.Math.Cos(DebugConeArcRad) : weaponSpec.ValidArc;

        // Primary hard target first (turret slot only — it IS the turret's lock; front/rear draw their
        // primary from their own fixed cone so they don't fire at an off-axis turret target). Included if
        // valid + in range. Accept a live target OR a no-HP mission destroyable (an active Kill target).
        if (includeHardTarget && Target != null && !Target.IsCorpse && !Target.IsInvincible
            && Position.Dist(Target.Position) <= rangeMax
            && (Target.GetCurrentHP() > 0
                || (Target is GraphicsObject && NpcInteractHandler.IsKillObjectiveTarget(Owner?.GetAsCharacter(), Target))))
            result.Add(Target);

        // Cone acquisition around the aim forward vector.
        if (Map != null && hasCone && result.Count < maxTargets)
        {
            // aimOffset is turret-relative to the vehicle heading (front=0, turret=WantedTurretDirection,
            // rear=PI). Compose it with the vehicle's world yaw so the cone axis is world-absolute
            // regardless of which way the car points. (WantedTurretDirection was live-confirmed as
            // vehicle-relative in v172 — accurate only when composed with vehYaw like this.)
            float vehFx = 2f * (Rotation.X * Rotation.Z + Rotation.W * Rotation.Y);
            float vehFz = 1f - 2f * (Rotation.X * Rotation.X + Rotation.Y * Rotation.Y);
            var worldAim = (float)System.Math.Atan2(vehFx, vehFz) + aimOffset;
            var fx = (float)System.Math.Sin(worldAim);
            var fz = (float)System.Math.Cos(worldAim);
            var candidates = new List<(ClonedObjectBase obj, float dot)>();
            foreach (var obj in Map.Objects.Values)
            {
                // Never target the shooter's own owner (character). This used to be reachable when
                // Vehicle.Faction didn't match the owning character's Faction (now fixed in
                // Character.LoadCurrentVehicle) -- keeping this explicit exclusion too since a player's
                // own character isn't a real combat entity while driving and shouldn't ever be a valid
                // target regardless of faction bookkeeping. See memory character-self-damage-bug.md.
                // Exclude the hard Target from the cone ONLY when it was already added at index 0 (turret
                // slot, includeHardTarget). For front/rear the hard target isn't pre-added, so let the cone
                // pick it up naturally if it happens to sit in that slot's fixed cone.
                if (obj == this || (includeHardTarget && obj == Target) || obj == Owner || !IsHostileFireTarget(obj))
                    continue;
                var dx = obj.Position.X - Position.X;
                var dy = obj.Position.Y - Position.Y;
                var dz = obj.Position.Z - Position.Z;
                // 3D cone. The client's cone (CVOGPhysicsUtils::FindDistanceToTarget @0x4e9aa0) is a full
                // 3D Havok cone-cast (hkConvexVerticesShape built from the arc half-angle acos(ValidArc),
                // cast against the target's rigid body), so it inherently rejects geometry above/below the
                // horizontal aim line. AutoCore previously flattened this to XZ (dy discarded), so a ceiling
                // directly overhead — tiny horizontal offset, huge vertical offset — read as point-blank
                // in-cone and got "shot" (same for decorative props on/under elevated boost ramps). Fold dy
                // into BOTH the range and the direction normalization (aim axis stays horizontal = (fx,0,fz),
                // since WantedTurretDirection is a yaw): an overhead object then sits at a near-90° angle to
                // the aim -> dot ~0 -> outside the arc. Ground-level targets (dy~0) are unaffected.
                var d2 = dx * dx + dy * dy + dz * dz;
                if (d2 > rangeMax * rangeMax || d2 < 0.0001f)
                    continue;
                var dot = (dx * fx + dz * fz) / (float)System.Math.Sqrt(d2); // cos(3D angle to horizontal aim)
                if (dot >= cosArc)
                    candidates.Add((obj, dot));
            }

            // Most-aligned with the aim first, so a single-target cone shot hits what you're pointing at.
            candidates.Sort((a, b) => b.dot.CompareTo(a.dot));
            foreach (var c in candidates)
            {
                if (result.Count >= maxTargets)
                    break;
                result.Add(c.obj);
            }
        }
        return result;
    }

    /// <summary>
    /// Gather every hostile/damageable object within <paramref name="radius"/> of a blast
    /// <paramref name="impact"/> point, excluding the shooter, its owner, and any object already hit by
    /// the direct shot (<paramref name="exclude"/>). Reuses the same candidate source (<see cref="Map"/>
    /// .Objects) and hostility gate (<see cref="IsHostileFireTarget"/>) as cone acquisition, so blast and
    /// cone stay consistent (creatures/vehicles by faction, demolishable world objects, mission targets).
    /// Pure 3D radius — an explosion is omnidirectional, no cone/arc. Used by explosive weapons
    /// (<see cref="WeaponSpecific.ExplosionRadius"/> &gt; 0).
    /// </summary>
    private List<ClonedObjectBase> AcquireExplosionTargets(
        Vector3 impact, float radius, HashSet<ClonedObjectBase> exclude)
    {
        var result = new List<ClonedObjectBase>();
        if (Map == null || radius <= 0f)
            return result;

        var r2 = radius * radius;
        foreach (var obj in Map.Objects.Values)
        {
            if (obj == this || obj == Owner || exclude.Contains(obj) || !IsHostileFireTarget(obj))
                continue;
            var dx = obj.Position.X - impact.X;
            var dy = obj.Position.Y - impact.Y;
            var dz = obj.Position.Z - impact.Z;
            if (dx * dx + dy * dy + dz * dz <= r2)
                result.Add(obj);
        }
        return result;
    }

    /// <summary>Hostility/damageability gate for server-side cone acquisition.</summary>
    private bool IsHostileFireTarget(ClonedObjectBase obj)
    {
        if (obj == null || obj.IsCorpse || obj.IsInvincible)
            return false;

        // IMPORTANT: check Creature/Vehicle FIRST — Creature derives from GraphicsObject, so the
        // GraphicsObject branch below would otherwise swallow every NPC and route it to the mission-only
        // check (this was the v184 regression that broke untargeted cone fire vs NPCs).
        if (obj is Creature || obj is Vehicle)
            return obj.GetCurrentHP() > 0 && obj.Faction != Faction; // alive + hostile faction

        // Non-creature/vehicle GraphicsObjects: valid if it's a destructible world object (the reactive
        // world — fences/rails/ruins/barrels: Flags bit12 clear + HP) OR an active mission destroy target
        // (often no HP — credited/destroyed in FireWeaponAtTarget). Indestructible scenery (bit12 set) is
        // skipped, so the cone can't level terrain/rock.
        if (obj is GraphicsObject go)
            return go.IsDemolishable || NpcInteractHandler.IsKillObjectiveTarget(Owner?.GetAsCharacter(), obj);

        return false;
    }

    /// <summary>
    /// Roll hit + damage for one target and apply it (TakeDamage, mission-destroy credit, death).
    /// The damage magnitude/crit/hit-miss come from the authentic <see cref="Combat.DamageCalculator"/>
    /// (server-authoritative — the client is display-only for player damage). Returns the dealt damage
    /// (&gt;0) and whether it critted, or (0, false) on miss / no-apply.
    /// <paramref name="isSprayTarget"/> = a secondary cone target (distance falloff); false = primary.
    /// </summary>
    private (short dealt, bool isCrit) FireWeaponAtTarget(ClonedObjectBase tgt, WeaponSpecific weaponSpec,
        Character attackerChar, int attackerLevel, Random rng, List<ClonedObjectBase> destroyQueue,
        bool isSprayTarget, float dist)
    {
        var result = Combat.DamageCalculator.Compute(
            attackerChar, attackerLevel, tgt, weaponSpec, rng, isSprayTarget, dist);
        if (result.Miss || result.Damage <= 0)
            return (0, false);

        var actualDamage = tgt.TakeDamage(result.Damage);

        if (actualDamage <= 0)
        {
            // No-HP mission destroyables: credit an active matching Kill objective.
            var attackerConn = attackerChar?.OwningConnection;
            if (attackerConn != null && !tgt.IsCorpse &&
                NpcInteractHandler.TryCreditKillObjectiveTarget(attackerConn, attackerChar, tgt))
            {
                tgt.SetMurderer(this);
                tgt.OnDeath(DeathType.Silent);
                attackerConn.SendGamePacket(new DestroyObjectPacket(tgt.ObjectId));
                TrySendCombatMessage(attackerChar, $"Destroyed {tgt.GetType().Name}#{tgt.ObjectId.Coid}", ChatType.CombatMessage_HighImportance);
            }
            return (0, false);
        }

        if (tgt.GetCurrentHP() <= 0)
        {
            tgt.SetMurderer(this);
            // A demolishable that is ALSO an active mission Kill target must still credit the objective:
            // once it has real HP it drains to 0 HERE instead of taking the no-HP credit branch above, so
            // e.g. the "Quick Thinking" condenser blew up (v197 FX) without registering mission progress.
            // TryCreditKillObjectiveTarget is a no-op for non-objective targets and sends no DestroyObject,
            // so there is no double-destroy. Credit before OnDeath so target state is still intact.
            var attackerConn = attackerChar?.OwningConnection;
            if (attackerConn != null)
                NpcInteractHandler.TryCreditKillObjectiveTarget(attackerConn, attackerChar, tgt);

            tgt.OnDeath(DeathType.Silent);
            // World destructibles (fences/rails/ruins/barrels) have HP but no death/corpse flow like
            // creatures — the client destroys (debris FX) on a DestroyObject. Creatures despawn via ghost.
            // TODO: ramming/collision damage as a second destruction source (loot-on-break landed v209).
            var isObject = tgt is GraphicsObject;
            // Defer the DestroyObject until AFTER the damage packet is sent (see ProcessCombatInternal),
            // so the client applies HP→0 and runs its own debris destruction instead of snapping.
            if (isObject)
            {
                destroyQueue.Add(tgt);
                // Diagnostic (chasing "invisible" objects being shot): pin any destroyed demolishable to
                // its map data so a residual invisible hit can be identified by CBID/type/flags.
                var go = (GraphicsObject)tgt;
                var goFlags = go.CloneBaseObject?.SimpleObjectSpecific.Flags ?? 0;
                Logger.WriteLog(LogType.Debug,
                    "Combat: destroyed object coid={0} cbid={1} type={2} flags=0x{3:X4} scale={4}",
                    tgt.ObjectId.Coid, tgt.CBID, go.ObjectType, goFlags, tgt.Scale);

                // Building/prop break loot (wad.xml tLootWeights, keyed by the destroyed object's own CBID).
                var lootCbid = LootManager.Instance.RollDestructionLoot(tgt.CBID);
                if (lootCbid.HasValue)
                {
                    if (LootManager.Instance.RequiresAutoLoot(lootCbid.Value) && attackerChar != null)
                    {
                        LootManager.Instance.AutoLootItem(lootCbid.Value, attackerChar);
                    }
                    else if (Map != null)
                    {
                        var angle = (float)(rng.NextDouble() * 2.0 * Math.PI);
                        var distance = 1.0f + (float)(rng.NextDouble() * 1.0);
                        var lootPosition = new Vector3(
                            tgt.Position.X + (float)Math.Cos(angle) * distance,
                            tgt.Position.Y,
                            tgt.Position.Z + (float)Math.Sin(angle) * distance);
                        LootManager.Instance.SpawnLootItem(lootCbid.Value, lootPosition, tgt.Rotation, Map);
                    }
                }
            }
            TrySendCombatMessage(attackerChar, $"{(isObject ? "Destroyed" : "Killed")} {tgt.GetType().Name}#{tgt.ObjectId.Coid}", ChatType.CombatMessage_HighImportance);
        }

        return ((short)Math.Clamp(actualDamage, 1, (int)short.MaxValue), result.IsCrit);
    }
}
