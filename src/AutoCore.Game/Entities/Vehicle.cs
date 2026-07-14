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
    // Null-safe: a spawned non-DB vehicle (e.g. an AI/template car with no character record) has DBData == null.
    // These are read unconditionally by GhostVehicle.PackUpdate's initial-update block, so an unguarded deref NREs
    // on the first scope tick and crashes the server. Defaults are behavior-neutral for DB-backed vehicles.
    public string Name => DBData?.Name ?? string.Empty;
    public uint PrimaryColor => DBData?.PrimaryColor ?? 0u;
    public uint SecondaryColor => DBData?.SecondaryColor ?? 0u;
    public byte Trim => DBData?.Trim ?? (byte)0;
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

    /// <summary>tVehicleTemplate index for a template-spawned AI vehicle — the client's vehicle+0x14c identity and
    /// the TargetIsTemplateVehicle kill-credit key (e.g. 580 = Gunny's Final-Exam car). -1 for normal player/DB
    /// vehicles. Set only by <see cref="InitializeFromTemplate"/>.</summary>
    public int TemplateId { get; private set; } = -1;
    public WheelSet WheelSet { get; private set; }

    // ===== SCAR NPC-AI/ghost seam placeholders (#14/#15) — inert unless EnableNpcAiEngine; easy to delete. =====
    /// <summary>Spawn-owner coid for a template/spawned AI vehicle. -1 = none. Wire is gated by EnableTemplateSpawnWire.</summary>
    public long SpawnOwnerCoid { get; set; } = -1;

    /// <summary>Assigned patrol/road path coid (-1 = none). Path wire block is gated by EnablePathWire.</summary>
    public long CoidCurrentPath { get; set; } = -1;
    public int ExtraPathId { get; set; } = -1;
    public float PatrolDistance { get; set; }
    public bool PathReversing { get; set; }
    public bool PathIsRoad { get; set; }

    /// <summary>Server-side AI runtime state for a driven NPC vehicle. Null for player vehicles.</summary>
    public Npc.NpcAiState NpcAi { get; set; }

    /// <summary>Adapter: SCAR GhostVehicle reads CurrentHeat/CurrentShield; our current-pool fields are Heat/Shield.</summary>
    public int CurrentHeat => Heat;
    public int CurrentShield => Shield;

    /// <summary>Minimum linear/angular speed that arms network-pose extrapolation.</summary>
    internal const float NetworkPoseMotionEpsilon = 0.05f;

    /// <summary>
    /// Dead-reckons this vehicle's pose for one sector tick so TNL keep-dirty rebroadcasts an
    /// advancing pose between C2S VehicleMoved packets. Safe before the ghost exists. Returns true
    /// when the pose moved. dt must be in (0,1).
    /// </summary>
    public bool AdvanceNetworkPose(float dt)
    {
        if (dt <= 0f || dt >= 1f)
            return false;

        if (IsCorpse)
            return false;

        var v = Velocity;
        var w = AngularVelocity;
        var speedSq = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
        var angSq = (w.X * w.X) + (w.Y * w.Y) + (w.Z * w.Z);
        var eps = NetworkPoseMotionEpsilon;
        if (speedSq <= eps * eps && angSq <= eps * eps)
            return false;

        if (speedSq > eps * eps)
        {
            Position = new Vector3(
                Position.X + (v.X * dt),
                Position.Y + (v.Y * dt),
                Position.Z + (v.Z * dt));
        }

        if (MathF.Abs(w.Y) > eps)
        {
            var half = w.Y * dt * 0.5f;
            var yawDelta = new Quaternion(0f, MathF.Sin(half), 0f, MathF.Cos(half));
            Rotation = MultiplyNetworkPoseQuaternion(yawDelta, Rotation);
        }

        Ghost?.SetMaskBits(GhostObject.PositionMask);
        return true;
    }

    private static Quaternion MultiplyNetworkPoseQuaternion(Quaternion a, Quaternion b)
    {
        return new Quaternion(
            (a.W * b.X) + (a.X * b.W) + (a.Y * b.Z) - (a.Z * b.Y),
            (a.W * b.Y) - (a.X * b.Z) + (a.Y * b.W) + (a.Z * b.X),
            (a.W * b.Z) + (a.X * b.Y) - (a.Y * b.X) + (a.Z * b.W),
            (a.W * b.W) - (a.X * b.X) - (a.Y * b.Y) - (a.Z * b.Z));
    }

    /// <summary>
    /// Applies a server-authoritative pose/velocity update (NPC movement tick) and marks the ghost's
    /// PositionMask dirty. Safe before the ghost exists. When dt &gt; 0, fills angular velocity /
    /// steering / acceleration from the previous pose for smoother client interpolation.
    /// </summary>
    public void ApplyServerMove(Vector3 position, Quaternion rotation, Vector3 velocity, float dt = 0f)
    {
        if (dt > 0f && dt < 1f)
        {
            var prevYaw = YawFromNetworkPoseQuaternion(Rotation);
            var nextYaw = YawFromNetworkPoseQuaternion(rotation);
            var dYaw = NormalizeNetworkPoseRadians(nextYaw - prevYaw);
            AngularVelocity = new Vector3(0f, dYaw / dt, 0f);
            Steering = Math.Clamp(dYaw / (MathF.PI * 0.25f * Math.Max(dt, 1e-3f)) * dt, -1f, 1f);

            var nextSpeed = MathF.Sqrt((velocity.X * velocity.X) + (velocity.Y * velocity.Y) + (velocity.Z * velocity.Z));
            Acceleration = nextSpeed > 0.05f ? 1f : 0f;
        }
        else
        {
            AngularVelocity = default;
        }

        Position = position;
        Rotation = rotation;
        Velocity = velocity;

        if (!ShouldSuppressPatrolPoseGhost())
            Ghost?.SetMaskBits(GhostObject.PositionMask);
    }

    /// <summary>
    /// True when continuous pose ghosting should be withheld so the retail client can drive the
    /// vehicle along its assigned path at frame rate (gated by GhostVehicle.EnableClientSidePathVisual).
    /// </summary>
    internal bool ShouldSuppressPatrolPoseGhost()
    {
        if (!GhostVehicle.EnableClientSidePathVisual)
            return false;
        if (CoidCurrentPath <= 0)
            return false;
        return NpcAi == null || NpcAi.CombatState == HBAICombatState.IdlePatrol;
    }

    private static float YawFromNetworkPoseQuaternion(Quaternion q)
    {
        var siny = 2f * ((q.W * q.Y) + (q.X * q.Z));
        var cosy = 1f - (2f * ((q.Y * q.Y) + (q.X * q.X)));
        return MathF.Atan2(siny, cosy);
    }

    private static float NormalizeNetworkPoseRadians(float a)
    {
        while (a > MathF.PI)
            a -= MathF.PI * 2f;
        while (a < -MathF.PI)
            a += MathF.PI * 2f;
        return a;
    }

    /// <summary>Test hook: stamps angular velocity without going through ApplyServerMove.</summary>
    internal void SetAngularVelocityForTests(Vector3 angularVelocity) => AngularVelocity = angularVelocity;

    /// <summary>Test hook: stamps linear velocity without going through ApplyServerMove.</summary>
    internal void SetVelocityForTests(Vector3 velocity) => Velocity = velocity;
    // ===== end SCAR seam =====

    // --- Live combat pools (v271): server-authoritative CURRENT values. Shield soaks damage before HP;
    // heat builds on weapon fire and locks firing at max (overheat); power is a skill reservoir (drained
    // later by the Commando last-stand). The client derives MAX heat/power itself from the equipped
    // powerplant, so only CURRENT is wired for those; shield wires current + max. Regen mirrors the client's
    // single 3000 ms heartbeat (raw per-beat deltas). See memory vehicle-pools-damage-pipeline.
    private const long PoolRegenPeriodMs = 3000; // player faction heartbeat cadence
    public int Shield { get; private set; }
    public int MaxShield { get; private set; }
    public int Heat { get; private set; }
    public int MaxHeat { get; private set; }
    public int Power { get; private set; }
    public int MaxPower { get; private set; }
    private long _poolRegenAccumMs;
    private int _shieldEmptyDelayBeats;
    private int _shieldRegenPerBeat;   // from the equipped shield generator's RaceShieldRegenerate
    private bool _poolsInitialized;     // fill pools once; later equips clamp (not refill) unless the source was just added
    private int _fireStreakBeats;       // heat firing-streak counter (client veh+0x154); heat builds from sustained fire
    // Per-CLASS level coefficient for max power (client CalculateMaximumMana table DAT_009cd0c8; BH class3=0.75).
    private static readonly float[] PowerLevelCoeff = { 0.6f, 1.0f, 1.0f, 0.75f };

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

    private static void TrySendCombatMessage(
        Character? attacker,
        string message,
        ChatType chatType = ChatType.CombatMessage_Regular,
        IReadOnlyCollection<TNLConnection>? extraWitnesses = null)
    {
        try
        {
            // Recipients: the attacker's own connection (null for an NPC shooter) UNION every victim
            // connection passed in, deduped. The victim send is what surfaces incoming NPC fire in the
            // player's combat log — an NPC attacker has no OwningConnection, so an attacker-only send
            // was dropped entirely (the same root cause the 0x2023 routing fixes).
            var recipients = new HashSet<TNLConnection>();
            if (attacker?.OwningConnection != null)
                recipients.Add(attacker.OwningConnection);
            if (extraWitnesses != null)
                foreach (var c in extraWitnesses)
                    if (c != null)
                        recipients.Add(c);

            if (recipients.Count == 0)
                return;

            // Simple rate limit per attacker to avoid flooding client chat. One check gates the whole
            // recipient set (keyed on the shooter coid) so multi-slot fire doesn't spam floaters.
            var now = Environment.TickCount64;
            var key = attacker?.ObjectId.Coid ?? 0;
            if (key != 0)
            {
                if (_lastCombatMsgByAttackerMs.TryGetValue(key, out var last) && now - last < 200)
                    return;
                _lastCombatMsgByAttackerMs[key] = now;
            }

            var msgLen = (short)(Encoding.UTF8.GetByteCount(message) + 1); // include null terminator
            foreach (var conn in recipients)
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

    private static void TrySendCombatHitProbe(Character? attacker, int actualDamage, IReadOnlyCollection<TNLConnection>? witnesses = null)
    {
        // Send minimal strings in different chat channels so we can see which UI the client uses.
        // (If none become "floating text", then floating text likely requires a different opcode/packet than Broadcast.)
        // Routed to the attacker AND every victim (witnesses) so an NPC-inflicted hit is visible too.
        TrySendCombatMessage(attacker, actualDamage.ToString(), ChatType.CombatMessage_Regular, witnesses);
        TrySendCombatMessage(attacker, actualDamage.ToString(), ChatType.CombatMessage_Health, witnesses);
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
        ComputeAndSetMaxPools();
    }

    /// <summary>
    /// Compute the max shield/heat/power pools and (re)fill them, mirroring the client. Max heat/power are
    /// derived CLIENT-side from the equipped powerplant (CalculateMaximumHeat / PowerMaximum), so the server
    /// keeps its own copies only to gate overheat + cap regen — it wires only CURRENT heat/power (shield
    /// wires current + max). Called from ComputeAndSetMaxHitPoints (spawn/load/equip).
    /// </summary>
    public void ComputeAndSetMaxPools()
    {
        var prevMaxPower = MaxPower;
        var prevMaxShield = MaxShield;

        var pp = (PowerPlant?.CloneBaseObject as CloneBasePowerPlant)?.PowerPlantSpecific;
        var driver = Owner?.GetAsCharacter();
        var charSpec = (driver?.CloneBaseObject as CloneBaseCharacter)?.CharacterSpecific;
        int level = driver?.GetLevel() ?? 1;
        int theory = driver?.Stats?.AttributeTheory ?? 0;
        int tech = driver?.Stats?.AttributeTech ?? 0;
        int cls = System.Math.Clamp((int)(charSpec?.Class ?? 0), 0, PowerLevelCoeff.Length - 1);

        // Max heat = ceil(level + Tech*0.5 + powerplant HeatMaximum) — client CalculateMaximumHeat @0x4f7360
        // (level coeff + class mult are all 1.0). Default 10 if no plant.
        MaxHeat = pp != null && pp.HeatMaximum > 0
            ? (int)System.Math.Ceiling(level + tech * 0.5f + pp.HeatMaximum)
            : 10;
        // Max power = ceil(level*classCoeff + Theory*2 + powerplant PowerMaximum) — client CalculateMaximumMana
        // @0x4f74c0 (Theory coeff hard 2.0; level coeff = per-class table). 0 when no powerplant.
        MaxPower = pp != null && pp.PowerMaximum > 0
            ? (int)System.Math.Ceiling(level * PowerLevelCoeff[cls] + theory * 2 + pp.PowerMaximum)
            : 0;

        // Shield capacity comes ONLY from the equipped SHIELD GENERATOR (client single-source veh+0x270, set
        // solely by SetRaceItem which validates item subtype==6). It is NEVER summed, and NEVER derived from the
        // vehicle chassis or armor: their nonzero RaceShieldFactor (10 / 5) are inert tSimpleObject base-table
        // defaults with RaceShieldRegenerate==0. (RE 2026-07-10, exhaustive 1.72M-instruction sweep: the ONLY
        // client reader of RaceShieldFactor is the item tooltip; there is no client-side shield-max calc, so the
        // "shield stuck at 10" on a generator-less vehicle was US streaming the chassis's inert 10 as the max.)
        // A real generator is the one with RaceShieldRegenerate > 0 (Hestia = "Shielding 25 (+2)" -> factor 25,
        // regen 2). No generator equipped -> MaxShield stays 0. Take the best generator (highest factor).
        MaxShield = 0;
        _shieldRegenPerBeat = 0;
        foreach (var soN in EnumerateShieldSources())
        {
            if (soN is not { } so || so.RaceShieldRegenerate <= 0 || so.RaceShieldFactor <= MaxShield) continue;
            MaxShield = so.RaceShieldFactor;
            _shieldRegenPerBeat = so.RaceShieldRegenerate;
        }

        if (!_poolsInitialized)
        {
            // First time the maxes are known -> fill.
            Shield = MaxShield;
            Power = MaxPower;
            Heat = 0;
            _poolsInitialized = true;
        }
        else
        {
            // Refill a pool only if its source was JUST (re)equipped (max went 0 -> positive) — e.g. re-equipping
            // the powerplant or shield generator; otherwise clamp to the new max (don't top off on every equip,
            // which was the "unequip anything refills power" bug).
            Power = prevMaxPower == 0 && MaxPower > 0 ? MaxPower : System.Math.Clamp(Power, 0, MaxPower);
            Shield = prevMaxShield == 0 && MaxShield > 0 ? MaxShield : System.Math.Clamp(Shield, 0, MaxShield);
            Heat = System.Math.Clamp(Heat, 0, MaxHeat * 2);
        }

        Ghost?.SetMaskBits(GhostVehicle.HeatMask | GhostVehicle.ShieldMask | GhostVehicle.ShieldMaxMask | GhostVehicle.PowerMask);
    }

    /// <summary>The equipped SHIELD GENERATOR is the only shield source (client single-source veh+0x270 set by
    /// SetRaceItem). It lives in the Hazard/RaceItem slot; the vehicle chassis and armor are NOT shield sources
    /// (their RaceShieldFactor 10/5 are inert base-table defaults, regen 0, filtered by the regen>0 gate in
    /// ComputeAndSetMaxPools). RE 2026-07-10.</summary>
    private System.Collections.Generic.IEnumerable<AutoCore.Game.CloneBases.Specifics.SimpleObjectSpecific?> EnumerateShieldSources()
    {
        yield return Hazard?.CloneBaseObject?.SimpleObjectSpecific;
        yield return RaceItem?.CloneBaseObject?.SimpleObjectSpecific;
    }

    /// <summary>Debug/test setters (used by /setpool) — clamp + flag the ghost so the client bar updates.</summary>
    public void SetShield(int v) { Shield = System.Math.Clamp(v, 0, MaxShield); if (Shield == 0) _shieldEmptyDelayBeats = 2; Ghost?.SetMaskBits(GhostVehicle.ShieldMask); }
    public void SetPower(int v) { Power = System.Math.Clamp(v, 0, MaxPower); Ghost?.SetMaskBits(GhostVehicle.PowerMask); }
    public void SetHeat(int v) { Heat = System.Math.Clamp(v, 0, MaxHeat * 2); Ghost?.SetMaskBits(GhostVehicle.HeatMask); }

    /// <summary>
    /// Vehicle damage application: SHIELD soaks first (client order armor/resist -> shield -> [power
    /// last-stand] -> HP), then the remainder hits HP. Returns the FULL hit magnitude (shield-absorbed +
    /// HP-lost) so callers report the whole hit number; the shield/HP split shows in the bars via the ghost
    /// masks. (The Commando power2hp last-stand will slot in between shield and HP once modes track a ratio.)
    /// </summary>
    public override int TakeDamage(int damage)
    {
        if (damage <= 0 || IsInvincible || IsCorpse)
            return 0;

        var total = damage;

        if (Shield > 0)
        {
            var absorbed = System.Math.Min(Shield, damage);
            Shield -= absorbed;
            damage -= absorbed;
            if (Shield == 0) _shieldEmptyDelayBeats = 2; // client: 2-beat delay before shield regen resumes
            Ghost?.SetMaskBits(GhostVehicle.ShieldMask);
        }

        if (damage > 0)
            base.TakeDamage(damage); // subtracts HP + flags the Health mask

        return total;
    }

    /// <summary>
    /// Per-tick pool regen, called from the sector main loop. The client regens all pools on ONE heartbeat
    /// every 3000 ms with RAW per-beat amounts (not dt-scaled), so we accumulate delta and apply exactly one
    /// step per 3000 ms: power += PowerRegenRate (cap max); heat -= CoolRate (floor 0); shield +=
    /// RaceShieldRegenerate (cap max, with a 2-beat delay after the shield empties).
    /// </summary>
    public void UpdatePools(long deltaMs)
    {
        if (IsCorpse) return;
        _poolRegenAccumMs += deltaMs;
        if (_poolRegenAccumMs < PoolRegenPeriodMs) return;
        _poolRegenAccumMs -= PoolRegenPeriodMs;

        var pp = (PowerPlant?.CloneBaseObject as CloneBasePowerPlant)?.PowerPlantSpecific;
        ulong dirty = 0;

        if (MaxPower > 0 && Power < MaxPower)
        {
            var regen = System.Math.Max(1, (int)(pp?.PowerRegenRate ?? 1));
            var np = System.Math.Min(MaxPower, Power + regen);
            if (np != Power) { Power = np; dirty |= GhostVehicle.PowerMask; }
        }

        // HEAT: firing-STREAK model (client OnHeartBeat @0x5fbea0). Heat is NOT added per shot — WeaponSpecific.Heat
        // is vestigial/unused. It builds from SUSTAINED fire: a streak counter ramps +1 per firing beat / -1 idle;
        // per-beat heat delta = (firing ? max(0, streak-2) : 0) - CoolRate. So brief taps net-cool, only sustained
        // fire climbs. Clamp [0, 2*MaxHeat]; on overheat reset the streak toward the cool rate (anti-runaway).
        {
            var firing = Firing != 0;
            _fireStreakBeats = firing ? _fireStreakBeats + 1 : System.Math.Max(0, _fireStreakBeats - 1);
            var cool = System.Math.Max(1, (int)(pp?.CoolRate ?? 0));
            var buildup = firing ? System.Math.Max(0, _fireStreakBeats - 2) : 0;
            var nh = System.Math.Clamp(Heat + buildup - cool, 0, System.Math.Max(1, MaxHeat) * 2);
            if (nh != Heat) { Heat = nh; dirty |= GhostVehicle.HeatMask; }
            if (MaxHeat > 0 && Heat >= MaxHeat) _fireStreakBeats = (int)System.Math.Round(cool * 0.7f);
        }

        if (MaxShield > 0 && Shield < MaxShield)
        {
            if (_shieldEmptyDelayBeats > 0)
            {
                _shieldEmptyDelayBeats--;
            }
            else if (_shieldRegenPerBeat > 0)
            {
                var ns = System.Math.Min(MaxShield, Shield + _shieldRegenPerBeat);
                if (ns != Shield) { Shield = ns; dirty |= GhostVehicle.ShieldMask; }
            }
        }

        if (dirty != 0) Ghost?.SetMaskBits(dirty);
    }

    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostVehicle();
        Ghost.SetParent(this);
    }

    /// <summary>
    /// Build this vehicle from a tVehicleTemplate row — the server mirror of the client's
    /// CVOGVehicle::InitializeFromTemplate @0x503780. Loads the chassis clonebase, its default wheelset, and the
    /// turret/front/melee weapons + armor from their CBIDs; sets the template's real HP (the bare chassis
    /// clonebase HP is ~1) + the given faction; and stamps <see cref="TemplateId"/> (the client vehicle+0x14c
    /// identity + the TargetIsTemplateVehicle kill-credit key). Module setters stay private to Vehicle. The
    /// caller assigns COIDs (vehicle + modules) and adds it to the map. Used by SpawnPoint template slots
    /// (e.g. #580 = Gunny's Final-Exam car). See data/re_reports/template_vehicle_580_car_spawn_design.md.
    /// </summary>
    internal void InitializeFromTemplate(EntityTemplates.VehicleTemplate template, int faction, ref long coidCounter)
    {
        LoadCloneBase(template.ChassisCbid);
        SetupCBFields();

        TemplateId = template.Id;
        Faction = faction;

        if (template.BaseHp > 0)
            HP = MaxHP = template.BaseHp;

        // Wheelset comes from the CHASSIS clonebase's DefaultWheelset (a chassis field, not a template field) —
        // matches the client, which reads chassis+0x3c -> +0x6f4. Without a wheelset the ghost streams a
        // wheel-less body.
        var wheelCbid = (CloneBaseObject as CloneBases.CloneBaseVehicle)?.VehicleSpecific.DefaultWheelset ?? 0;
        if (wheelCbid > 0)
            WheelSet = BuildTemplateModule<WheelSet>(wheelCbid, ref coidCounter);

        if (template.TurretWeaponCbid > 0)
            WeaponTurret = BuildTemplateModule<Weapon>(template.TurretWeaponCbid, ref coidCounter);
        if (template.FrontWeaponCbid > 0)
            WeaponFront = BuildTemplateModule<Weapon>(template.FrontWeaponCbid, ref coidCounter);
        if (template.MeleeWeaponCbid > 0)
            WeaponMelee = BuildTemplateModule<Weapon>(template.MeleeWeaponCbid, ref coidCounter);
        if (template.ArmorCbid > 0)
            Armor = BuildTemplateModule<Armor>(template.ArmorCbid, ref coidCounter);

        // Driver: the template's driver creature rides IN the car (attached as Owner, not added to the map as a
        // separate targetable entity). The client colors a vehicle's name by its owner/driver faction — Gunny's
        // driver #12554 is faction 0 (Hestia), so the car renders WHITE ("[Armsman 'Gunny' Sioux]"), the friendly
        // "duel" color from retail, NOT a hostile red. Without an owner the client falls back to teal. The car's
        // own Faction (from the SpawnPoint) still drives server-side damageability. Also the eventual AI entity.
        if (template.DriverCbid > 0)
        {
            var driver = new Creature();
            driver.LoadCloneBase(template.DriverCbid);
            driver.SetupCBFields();
            driver.SetCoid(coidCounter++, false);
            driver.Level = (byte)System.Math.Max(1, System.Math.Min(255, (int)template.BaseLevel));
            SetOwner(driver);
        }
    }

    /// <summary>Load a sub-module (wheelset/weapon/armor) from a clonebase id and give it a unique local COID so
    /// the ghost stream can reference it. Used only by <see cref="InitializeFromTemplate"/>.</summary>
    private static T BuildTemplateModule<T>(int cbid, ref long coidCounter) where T : SimpleObject, new()
    {
        var module = new T();
        module.LoadCloneBase(cbid);
        module.SetupCBFields();
        module.SetCoid(coidCounter++, false);
        return module;
    }

    /// <summary>Repair-pad / SCAB-field heal tick: raise HP toward MaxHP by up to <paramref name="amount"/> (never
    /// above max) and flag a stats resend so the client sees it. Returns true if any HP was restored. Driven by
    /// RepairPadManager (mission 3050 "repair your vehicle at a SCAB field"; the pad trigger completes the
    /// objective once health reaches 100% via the type-7 var[64]).</summary>
    public bool ApplyRepairTick(int amount)
    {
        if (amount <= 0 || HP >= MaxHP)
            return false;

        HP = System.Math.Min(MaxHP, HP + amount);
        Ghost?.SetMaskBits(StatsReSendMask);
        return true;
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

            // SCAR seam (#14): keep the create-buffer path fields at the comb-r2 literals unless the
            // master + path-wire levers are on and a real path is assigned (byte-identical when off).
            if (Npc.NpcEngineToggle.Enabled && GhostVehicle.EnablePathWire && CoidCurrentPath > 0)
            {
                vehiclePacket.CurrentPathId = (int)CoidCurrentPath;
                vehiclePacket.ExtraPathId = ExtraPathId;
                vehiclePacket.PatrolDistance = PatrolDistance;
                vehiclePacket.PathReversing = PathReversing;
                vehiclePacket.PathIsRoad = PathIsRoad;
            }
            else
            {
                vehiclePacket.CurrentPathId = -1;
                vehiclePacket.ExtraPathId = 0;
                vehiclePacket.PatrolDistance = 0.0f;
                vehiclePacket.PathReversing = false;
                vehiclePacket.PathIsRoad = false;
            }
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
        if (packet.ObjectId != ObjectId)
            throw new Exception("WTF? Someone else moves me?");

        // Update position (even if ghost is not ready — exploration must still track travel).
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

        // Track map exploration before the ghost-ready gate so early travel still reveals fog.
        ExplorationManager.Instance.OnVehicleMoved(this);

        if (Ghost == null)
            return;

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

    /// <summary>
    /// Collects the DISTINCT client connections that must witness this tick's combat: the ATTACKER's
    /// connection (null when the attacker is an NPC — <see cref="Owner"/> is a driver Creature, not a
    /// Character) UNION every VICTIM's connection, resolved from each hit's target TFID via
    /// <see cref="ObjectManager"/> then <see cref="ClonedObjectBase.GetSuperCharacter"/>. Deduped so a
    /// connection that is both attacker and victim only receives one copy. This is SCAR parity
    /// (TrySendDamagePacket): the 0x2023 packet used to go only to the attacker's connection, so an
    /// NPC-fired shot (no attacker connection) was dropped and the player-victim never saw it.
    /// </summary>
    private HashSet<TNLConnection> CollectCombatWitnessConnections(Character? attackerChar, DamagePacket packet)
    {
        var connections = new HashSet<TNLConnection>();

        if (attackerChar?.OwningConnection != null)
            connections.Add(attackerChar.OwningConnection);

        foreach (var (target, _, _, _) in packet.Hits)
        {
            var victimConn = ObjectManager.Instance.GetObject(target)?.GetSuperCharacter(false)?.OwningConnection;
            if (victimConn != null)
                connections.Add(victimConn);
        }

        return connections;
    }

    private void ProcessCombatInternal()
    {
        if (Firing <= 0)
            return;

        var nowMs = Environment.TickCount64;
        var attackerLevel = Owner?.GetAsCreature()?.GetLevel() ?? 1;
        var attackerChar = Owner?.GetAsCharacter();
        var rng = new Random(unchecked((int)(nowMs ^ ObjectId.Coid)));
        // Active Combat/Battle Mode effect (refire/accuracy/crit/damage modifiers); None if no mode selected.
        var battleMode = Combat.BattleModeEffect.ForCharacter(attackerChar, attackerLevel);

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

        // Recipient set for this tick's combat packets: the attacker's connection UNION every victim's
        // (deduped). An NPC shooter's Owner is a driver Creature, not a Character, so attackerChar is null
        // and an attacker-only send DROPS the packet — the player-victim never renders the shot and HP
        // falls silently. Resolving each hit's victim connection is the fix that makes NPC fire visible.
        // Computed once and reused for the damage packet AND the destroy sends. Recipients only — the
        // packet bytes/format are untouched.
        var witnesses = CollectCombatWitnessConnections(attackerChar, damagePacket);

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

            TrySendCombatHitProbe(attackerChar, damagePacket.Hits[0].Damage, witnesses);
            foreach (var conn in witnesses)
                try { conn.SendGamePacket(damagePacket, skipOpcode: true); }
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
        // DestroyObject that arrives before the damage. Routed to the same witness set so a destroyed
        // player vehicle (and the attacker) both see the removal, not just the attacker.
        foreach (var obj in destroyQueue)
        {
            var destroy = new DestroyObjectPacket(obj.ObjectId);
            foreach (var conn in witnesses)
                try { conn.SendGamePacket(destroy); }
                catch { }
        }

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

            // Overheat lock (client IsHeatOk @0x56aca0): a pure threshold, no timer — while heat >= maxHeat
            // this slot can't fire; it auto-unlocks the moment heat cools back below max.
            if (MaxHeat > 0 && Heat >= MaxHeat)
                return;

            // Cooldown / rate-of-fire gating (per slot, against the slot's own last-fire stamp). The active
            // battle mode scales the cooldown (Frenzy x0.9 = fires faster, Sharpshooter/Sniper x2 = slower).
            var cooldownMs = weaponSpec.RechargeTime > 0 ? weaponSpec.RechargeTime : 500;
            var effectiveCooldown = battleMode.RefireMultiplier > 0f
                ? (long)(cooldownMs * battleMode.RefireMultiplier) : cooldownMs;
            if (nowMs - lastFireMs < effectiveCooldown)
                return;
            lastFireMs = nowMs;

            // PER-SHOT HEAT — the PRIMARY heat channel (RE 2026-07-10; supersedes v273's wrong "Heat is
            // vestigial"). Client DoFireCheck @0x56c860 -> CVOGWeapon::AdjustHeat @0x56ad00 adds the weapon's
            // "Heat Per Shot" (WeaponSpecific.Heat = client weapon+0xd4, shown in the tooltip) to vehicle heat
            // on every TRIGGER-PULL, before target resolution — so firing into empty air still heats up. Clamp
            // to [0, 2*MaxHeat] (client 200% overshoot). The overheat gate above then blocks the NEXT shot until
            // UpdatePools cools heat back below MaxHeat, giving the fire->overheat->cool->fire loop. The
            // UpdatePools streak model stays as the SECONDARY sustained-fire term. (Weapons do NOT cost power:
            // Power-Per-Shot is 0 on player weapons; power is the skills resource.)
            if (weaponSpec.Heat > 0 && MaxHeat > 0)
            {
                Heat = System.Math.Clamp(Heat + weaponSpec.Heat, 0, MaxHeat * 2);
                Ghost?.SetMaskBits(GhostVehicle.HeatMask);
            }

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
                    tgt, weaponSpec, attackerChar, attackerLevel, rng, destroyQueue, isSprayTarget, dist, battleMode);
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
                        splashTgt, weaponSpec, attackerChar, attackerLevel, rng, destroyQueue, true, sdist, battleMode);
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
        if (includeHardTarget && Target != null && Target != this && Target != Owner
            && !Target.IsCorpse && !Target.IsInvincible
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
        bool isSprayTarget, float dist, Combat.BattleModeEffect battleMode)
    {
        var result = Combat.DamageCalculator.Compute(
            attackerChar, attackerLevel, tgt, weaponSpec, rng, isSprayTarget, dist, battleMode);
        if (result.Miss || result.Damage <= 0)
            return (0, false);

        // SCAR seam (#14): pass the attacker so NPCs aggro their attacker (inert without NpcAi).
        var actualDamage = tgt.TakeDamage(result.Damage, this);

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
