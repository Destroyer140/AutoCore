namespace AutoCore.Game.EntityTemplates;

/// <summary>
/// A <c>tVehicleTemplate</c> row (wad.xml) — a "template vehicle": an AI vehicle built from a chassis + driver
/// + weapon/armor clonebases at spawn time, keyed by its own template index (NOT a clonebase id). Reverse-
/// engineered from <c>CVOGVehicle::InitializeFromTemplate @0x503780</c> + the 0x180-byte SVehicleTemplate
/// struct (std::map CVOGSpawnPoint::sm_mapVehicleTemplates @0x00b047a0, filled by InitTemplates @0x565640 /
/// DBReader::ReadVehicleTemplates @0x7c6110). The client stamps the template index onto the spawned vehicle at
/// <c>vehicle+0x14c</c> — that field is the vehicle's identity and the kill-credit key for
/// <c>Kill{TargetIsTemplateVehicle=true}</c> objectives (e.g. Final Exam mission 3037 objId 5422 kills
/// template #580, "Armsman 'Gunny' Sioux", chassis 12425). See
/// data/re_reports/template_vehicle_580_car_spawn_design.md.
/// </summary>
public class VehicleTemplate
{
    public int Id;                 // IDVehicleTemplate — the template index + the vehicle+0x14c identity/kill key
    public int ChassisCbid;        // CBIDVehicle   — the vehicle chassis clonebase (Type=Vehicle)
    public int DriverCbid;         // CBIDDriver    — the driver creature clonebase
    public int TurretWeaponCbid;   // CBIDWeaponTurret — turret/primary weapon (slot 0), -1 = none
    public int FrontWeaponCbid;    // CBIDWeaponFront  — front weapon (slot 1), -1 = none
    public int DropWeaponCbid;     // CBIDWeaponDrop   — dropper weapon (slot 2), -1 = none
    public int MeleeWeaponCbid;    // CBIDWeaponMelee  — melee weapon, -1 = none
    public int ArmorCbid;          // CBIDArmor     — armor clonebase, -1 = none
    public short BaseLevel;        // sinBaseLevel  — the vehicle/driver level
    public int BaseHp;             // intBaseHP     — real max HP (overrides the chassis clonebase hp, often 1)
    public int LootTableId;        // intLootTableID
    public string Name = string.Empty; // strShortDesc — display name (e.g. "Armsman 'Gunny' Sioux")
}
