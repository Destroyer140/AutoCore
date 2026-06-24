namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.CloneBases.Specifics;
using AutoCore.Game.Constants;
using AutoCore.Utils.Extensions;

public class CreatePowerPlantPacket : CreateSimpleObjectPacket
{
    public override GameOpcode Opcode => GameOpcode.CreatePowerPlant;

    public PowerPlantSpecific PowerPlantSpecific { get; set; }
    public float Mass { get; set; }
    public float SkillCooldown { get; set; }
    public string Name { get; set; }

    public override void Write(BinaryWriter writer)
    {
        Write(writer, true);
    }

    public void Write(BinaryWriter writer, bool includePadding)
    {
        base.Write(writer, includePadding);

        PowerPlantSpecific.Write(writer);

        writer.Write(Mass);
        writer.WriteUtf8StringOn(Name, 100);
        writer.Write(SkillCooldown);
    }

    public new static void WriteEmptyPacket(BinaryWriter writer)
    {
        WriteEmptyPacket(writer, true);
    }

    public new static void WriteEmptyPacket(BinaryWriter writer, bool includePadding)
    {
        CreateSimpleObjectPacket.WriteEmptyPacket(writer, includePadding);

        writer.BaseStream.Position += 120;
    }
}