namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Utils.Extensions;

public class CreateVehiclePacket : CreateSimpleObjectPacket
{
    public override GameOpcode Opcode => GameOpcode.CreateVehicle;

    public long CoidCurrentOwner { get; set; }
    public int CoidSpawnOwner { get; set; }
    public int[] Tricks { get; } = new int[8];
    public uint PrimaryColor { get; set; }
    public uint SecondaryColor { get; set; }
    public short ArmorAdd { get; set; }
    public int PowerMaxAdd { get; set; }
    public int HeatMaxAdd { get; set; }
    public short CooldownAdd { get; set; }
    public short InventorySlots { get; set; }
    public float MaxWeightWeaponFront { get; set; }
    public float MaxWeightWeaponTurret { get; set; }
    public float MaxWeightWeaponRear { get; set; }
    public float MaxWeightArmor { get; set; }
    public float MaxWeightPowerPlant { get; set; }
    public float SpeedAdd { get; set; }
    public float BrakesMaxTorqueFrontMultiplier { get; set; }
    public float BrakesMaxTorqueRearAdjustMultiplier { get; set; }
    public float SteeringMaxAngleMultiplier { get; set; }
    public float SteeringFullSpeedLimitMultiplier { get; set; }
    public float AVDNormalSpinDampeningMultiplier { get; set; }
    public float AVDCollisionSpinDampeningMultiplier { get; set; }
    public float KMTravelled { get; set; }
    public bool IsTrailer { get; set; }
    public bool IsInventory { get; set; }
    public bool IsActive { get; set; }
    public byte Trim { get; set; }
    public CreateSimpleObjectPacket CreateOrnament { get; set; }
    public CreateSimpleObjectPacket CreateRaceItem { get; set; }
    public CreatePowerPlantPacket CreatePowerPlant { get; set; }
    public CreateWheelSetPacket CreateWheelSet { get; set; }
    public CreateArmorPacket CreateArmor { get; set; }
    public CreateWeaponPacket CreateWeaponMelee { get; set; }
    public CreateWeaponPacket[] CreateWeapons { get; set; } = new CreateWeaponPacket[3];
    public int CurrentPathId { get; set; }
    public int ExtraPathId { get; set; }
    public float PatrolDistance { get; set; }
    public bool PathReversing { get; set; }
    public bool PathIsRoad { get; set; }
    public int TemplateId { get; set; }
    public long MurdererCoid { get; set; }
    public int[] WeaponsCBID { get; } = new int[3];
    public string Name { get; set; }

    /// <summary>
    /// Login CreateVehicle keeps nested filled bodies unpadded (v19 hybrid).
    /// Sector CreateVehicleExtended overrides to true — retail expects +4 on filled sub-objects.
    /// </summary>
    protected virtual bool NestedFilledUsesPadding => false;

    public override void Write(BinaryWriter writer)
    {
        var startPos = writer.BaseStream.Position;
        // The framing prepends a 4-byte opcode, so packet.Write begins at startPos (=4) while the client
        // reads every ABSOLUTE field from the opcode at wire byte 0. Anchor modules/cargo to wire 0.
        // (Sequential fields below — CBID, CoidCurrentOwner@0xD8 — flow naturally and are unaffected.)
        var basePos = startPos - 4;

        base.Write(writer);

        writer.Write(CoidCurrentOwner);   // client reads at 0xD8 (LinkVehicle owner)
        writer.Write(CoidSpawnOwner);

        for (var i = 0; i < 8; ++i)
            writer.Write(Tricks[i]);

        writer.Write(PrimaryColor);
        writer.Write(SecondaryColor);
        writer.Write(ArmorAdd);

        writer.BaseStream.Position += 2;

        writer.Write(PowerMaxAdd);
        writer.Write(HeatMaxAdd);
        writer.Write(CooldownAdd);
        writer.Write(InventorySlots);
        writer.Write(MaxWeightWeaponFront);
        writer.Write(MaxWeightWeaponTurret);
        writer.Write(MaxWeightWeaponRear);
        writer.Write(MaxWeightArmor);
        writer.Write(MaxWeightPowerPlant);
        writer.Write(SpeedAdd);
        writer.Write(BrakesMaxTorqueFrontMultiplier);
        writer.Write(BrakesMaxTorqueRearAdjustMultiplier);
        writer.Write(SteeringMaxAngleMultiplier);
        writer.Write(SteeringFullSpeedLimitMultiplier);
        writer.Write(AVDNormalSpinDampeningMultiplier);
        writer.Write(AVDCollisionSpinDampeningMultiplier);
        writer.Write(KMTravelled);
        writer.Write(IsTrailer);
        writer.Write(IsInventory);
        writer.Write(IsActive);
        writer.Write(Trim);

        var filledPad = NestedFilledUsesPadding;

        // Module sub-objects at binary-verified absolute offsets (Ghidra: FUN_00504480 / FUN_004fedc0
        // and the per-module setter VOG_Log strings). Each module SLOT is [4-byte CreateXxx sub-opcode
        // header][sub-packet body]; the client reads the module's CBID at slotOffset+4 and TFID at
        // slotOffset+0x90. The header is what places CBID/TFID correctly — the absolute-offset rewrites
        // dropped it, landing CBID/TFID 4 bytes early -> malformed module -> wheelless + transform AV.
        //   0x158 ornament (SimpleObject)        0x230 raceitem (SimpleObject)
        //   0x308 powerplant -> vehicle+0x268    0x458 wheelset -> vehicle+0x258
        //   0x5B0 armor      -> vehicle+0x254    0x708 melee weapon
        //   0x890/0xA18/0xBA0 weapons -> vehicle+0x260[] (stride 0x188)

        writer.BaseStream.Position = basePos + 0x158;
        writer.Write(GameOpcode.CreateSimpleObject);
        if (CreateOrnament != null) CreateOrnament.Write(writer, filledPad);
        else WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0x230;
        writer.Write(GameOpcode.CreateSimpleObject);
        if (CreateRaceItem != null) CreateRaceItem.Write(writer, filledPad);
        else WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0x308;
        writer.Write(GameOpcode.CreatePowerPlant);
        if (CreatePowerPlant != null) CreatePowerPlant.Write(writer, filledPad);
        else CreatePowerPlantPacket.WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0x458;
        writer.Write(GameOpcode.CreateWheelSet);
        CreateWheelSet.Write(writer, filledPad);

        writer.BaseStream.Position = basePos + 0x5B0;
        writer.Write(GameOpcode.CreateArmor);
        if (CreateArmor != null) CreateArmor.Write(writer, filledPad);
        else CreateArmorPacket.WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0x708;
        writer.Write(GameOpcode.CreateWeapon);
        if (CreateWeaponMelee != null) CreateWeaponMelee.Write(writer, filledPad);
        else CreateWeaponPacket.WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0x890;
        writer.Write(GameOpcode.CreateWeapon);
        if (CreateWeapons[0] != null) CreateWeapons[0].Write(writer, filledPad);
        else CreateWeaponPacket.WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0xA18;
        writer.Write(GameOpcode.CreateWeapon);
        if (CreateWeapons[1] != null) CreateWeapons[1].Write(writer, filledPad);
        else CreateWeaponPacket.WriteEmptyPacket(writer, false);

        writer.BaseStream.Position = basePos + 0xBA0;
        writer.Write(GameOpcode.CreateWeapon);
        if (CreateWeapons[2] != null) CreateWeapons[2].Write(writer, filledPad);
        else CreateWeaponPacket.WriteEmptyPacket(writer, false);

        // Trailing fields. Base CreateVehicle size = 0xD78 (3448), confirmed by the cargo-inventory
        // offset the Extended packet appends at.
        writer.BaseStream.Position = basePos + 3360;
        writer.Write(CurrentPathId);
        writer.Write(ExtraPathId);
        writer.Write(PatrolDistance);
        writer.Write(PathReversing);
        writer.Write(PathIsRoad);

        writer.BaseStream.Position = basePos + 3378;
        writer.Write(TemplateId);

        writer.BaseStream.Position = basePos + 3386;
        writer.Write(MurdererCoid);

        for (var i = 0; i < 3; ++i)
            writer.Write(CreateWeapons[i]?.CBID ?? -1);

        // Vehicle custom name. The client reads it at wire 0xD54 (basePos+3412), but the fields written
        // above only reach 0xD4E — i.e. the client expects 6 more bytes between MurdererCoid and the name
        // (likely 3 weapon entries of CBID+2 = 18 bytes vs the 12 bare CBIDs written here). Writing the name
        // at its natural position put it 6 bytes early, so the client rendered name[6:] (Phoenix -> "*x*",
        // Commando_Car -> "*do_Car*"). Anchor the name explicitly at the client's offset. (v206)
        writer.BaseStream.Position = basePos + 3412;
        writer.WriteUtf8StringOn(Name, 33);

        // basePos is wire byte 0, so the base body ends at wire 0xD78 (3448) — exactly where
        // CreateVehicleExtended appends NumInventorySlots (the client reads it at param_1[0x35e]=0xD78).
        writer.BaseStream.Position = basePos + 3448;
    }
}
