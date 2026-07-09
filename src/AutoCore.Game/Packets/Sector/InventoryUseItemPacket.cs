namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server "use consumable / skill item" request (opcode 0x2045).
/// Sent by VOGClient::UseItem @0x941d50 (40-byte payload) ONLY for items whose blueprint has the
/// "usable" flag set (bit 0x80 at clonebase+0x3f2); non-usable items get equipped instead.
/// Wire layout (verified from the send at @0x941d50):
///   +0x08..+0x0f: item COID (i64, from item+0x160/+0x164)
///   +0x10..+0x1f: target TFID (16 bytes, the VerifyChosenTarget result — self/none for untargeted
///                 consumables). We read the coid (+0x10) and global (+0x18) for future targeted effects.
///   +0x20:        trailing 0 byte
/// </summary>
public class InventoryUseItemPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryUseItem; // 0x2045

    public long ItemCoid { get; set; }
    public long TargetCoid { get; set; }
    public bool TargetGlobal { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x08;
        ItemCoid = reader.ReadInt64();
        reader.BaseStream.Position = 0x10;
        TargetCoid = reader.ReadInt64();
        reader.BaseStream.Position = 0x18;
        TargetGlobal = reader.ReadByte() != 0;
    }
}
