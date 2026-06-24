namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client XP grant (opcode 0x205F).
/// Client Net_GiveXP_0x205f (FUN_0080ae70) reads amount at packet+0x04
/// and optional flag byte at packet+0x08 (-1 = unused).
/// </summary>
public class GiveXPPacket : BasePacket
{
    public const int AmountOffset = 4;
    public const int FlagOffset = 8;

    public override GameOpcode Opcode => GameOpcode.GiveXP;

    public int Amount { get; set; }

    /// <summary>
    /// Optional client flag; -1 means skip (retail default when unused).
    /// </summary>
    public sbyte Flag { get; set; } = -1;

    public override void Write(BinaryWriter writer)
    {
        writer.Write(Amount);
        writer.Write(Flag);
        writer.BaseStream.Position = FlagOffset + 1;
    }
}