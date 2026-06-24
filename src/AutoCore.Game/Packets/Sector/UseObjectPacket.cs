namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Game.Structures;

/// <summary>
/// Client→server NPC/world object use (opcode 0x2072).
/// Layout matches Genesis.Shared HandleUseObject: pad(4) + useType(i32) + pad(4) + target TFID.
/// </summary>
public class UseObjectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.UseObject;

    public int UseType { get; set; }
    public TFID Target { get; set; } = new();

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position += 4;
        UseType = reader.ReadInt32();
        reader.BaseStream.Position += 4;
        Target = reader.ReadTFID();
    }
}