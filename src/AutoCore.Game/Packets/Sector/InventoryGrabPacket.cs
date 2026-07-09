namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server inventory grab request (0x2034). Layout from CWndInventory_SendGrabPacket @0x860e20 (len 0x20).
/// Reader stream includes the opcode at 0 (HandlePacket consumes uint32 first — absolute offsets below).
///   +0x08..+0x0f: ItemCoid
///   +0x10: Item subtype (item+0x168)
///   +0x14: NOT stack count in this client build (pointer-ish garbage — do not echo to response)
///   +0x18: InvType for attach (2 = vehicle cargo per SendGrabPacketAlt @0x862d90)
/// </summary>
public class InventoryGrabPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryGrab;

    public long Coid { get; set; }
    public byte ItemSubtype { get; set; }
    public byte InvType { get; set; } = 2;
    /// <summary>Requested grab amount (GrabItem @0x860e20 param_2 @wire+0x1c). For a stack-split (shift+LMB
    /// number pad) this is the split amount; a whole grab sends the full quantity. 0 = treat as whole grab.</summary>
    public int RequestedCount { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x08;
        Coid = reader.ReadInt64();
        reader.BaseStream.Position = 0x10;
        ItemSubtype = reader.ReadByte();
        reader.BaseStream.Position = 0x18;
        InvType = reader.ReadByte();
        reader.BaseStream.Position = 0x1c;
        RequestedCount = reader.ReadInt32();
    }
}
