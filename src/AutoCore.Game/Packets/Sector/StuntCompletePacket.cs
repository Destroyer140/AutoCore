namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Structures;

/// <summary>
/// Client→server stunt report (opcode 0x2063).
/// Ghidra @ 0x0053D316: 64-byte buffer — opcode + 12-byte pad + 12 floats (stunt vec4 x2) + height/time/distance.
/// TNL strips the opcode before Read(); payload is 60 bytes.
/// </summary>
public class StuntCompletePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.StuntComplete;

    public byte[] HeaderPad { get; set; } = new byte[12];
    public Vector4 StuntVectorA { get; set; }
    public Vector4 StuntVectorB { get; set; }
    public float Height { get; set; }
    public float Time { get; set; }
    public float Distance { get; set; }
    public byte[] TailPad { get; set; } = new byte[4];

    public override void Read(BinaryReader reader)
    {
        HeaderPad = reader.ReadBytes(12);
        StuntVectorA = Vector4.ReadNew(reader);
        StuntVectorB = Vector4.ReadNew(reader);
        Height = reader.ReadSingle();
        Time = reader.ReadSingle();
        Distance = reader.ReadSingle();
        TailPad = reader.ReadBytes(4);
    }
}