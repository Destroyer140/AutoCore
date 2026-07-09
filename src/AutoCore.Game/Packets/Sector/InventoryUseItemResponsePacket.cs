namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client "use item" result (opcode 0x2046).
/// Consumed by Process_EMSG_Sector_InventoryUseItem_Response @0x810280:
///   +0x08..+0x0f: item COID (i64) — resolved in the vehicle cargo inventory (char+0x250 → +0x2b0).
///   +0x10:        NewCount (i32). If &lt; 1 the client REMOVES + destroys the item; otherwise it calls
///                 SetQuantity(NewCount) on it.
///   +0x14:        Charges (i16) — remaining uses, stored at item+0x180.
/// Sent with skipOpcode:true (the opcode lives in the payload at [0..3]).
/// </summary>
public class InventoryUseItemResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryUseItemResponse; // 0x2046

    public long ItemCoid { get; set; }
    public int NewCount { get; set; } = 1;
    public short Charges { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.Write((ushort)Opcode); // [0..1]
        writer.Write((ushort)0);      // [2..3]
        writer.BaseStream.Position = 0x08; writer.Write(ItemCoid);
        writer.BaseStream.Position = 0x10; writer.Write(NewCount);
        writer.BaseStream.Position = 0x14; writer.Write(Charges);
        writer.BaseStream.SetLength(0x16);
    }
}
