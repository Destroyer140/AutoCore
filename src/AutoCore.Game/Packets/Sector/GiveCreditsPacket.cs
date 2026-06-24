namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client credits grant (opcode 0x205E).
/// Client Net_GiveCredits_0x205e (FUN_0080cac0) reads 64-bit amount at packet+0x08/+0x0C
/// via FUN_005355a0 (adds to character currency at +0x720/+0x724).
/// </summary>
public class GiveCreditsPacket : BasePacket
{
    public const int AmountLowOffset = 8;
    public const int AmountHighOffset = 12;

    public override GameOpcode Opcode => GameOpcode.GiveCredits;

    public long Amount { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.BaseStream.Position = AmountLowOffset;
        var low = (int)(Amount & 0xFFFFFFFF);
        var high = (int)(Amount >> 32);
        writer.Write(low);
        writer.Write(high);
        writer.BaseStream.Position = AmountHighOffset + 4;
    }
}