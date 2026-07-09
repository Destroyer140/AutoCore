namespace AutoCore.Game.Inventory;

/// <summary>
/// Vehicle equipment slots (maps to the client paperdoll). In Auto Assault everything except the
/// Ignition key (the chassis selector) is swappable in the field. AutoCore currently models
/// Armor/PowerPlant/WheelSet/Weapon*/Ornament/RaceItem as typed Vehicle properties; Ignition and
/// Hazard (shield generator) have no server field yet (Vehicle.GetEquipped returns null for them).
/// See inventory-equip-system memory for the full plan.
/// </summary>
public enum EquipSlot
{
    Armor,
    PowerPlant,
    WheelSet,
    WeaponFront,
    WeaponTurret,
    WeaponRear,
    WeaponMelee,
    Ornament,
    RaceItem,
    Ignition,
    Hazard,
}
