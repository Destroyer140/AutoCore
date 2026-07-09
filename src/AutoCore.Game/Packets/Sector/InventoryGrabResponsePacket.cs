namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client inventory grab response (0x2035). Net_HandleInventoryGrabResponse @0x811be0.
/// Same framing as equip/unequip responses: opcode MUST be embedded at [0..3]; the sector RPC
/// does not prepend it — dispatcher reads *pkt as opcode (proven: unequip without payload opcode
/// never reached 0x813bf0; grab with zeros at [0..3] never reaches 0x811be0).
/// Wire layout:
///   +0x08..+0x0f: ItemCoid (LookupByTfid @0x004bb950, global @+0x10)
///   +0x18: InvType byte → DL for CVOGClient_AttachItemToCursor @0x0093d6e0 (2=cargo)
///   +0x19: GridY
///   +0x1c: Grab count (int32, use 1 for modules)
///   +0x20: SplitFlag byte (0 = simple grab @0x00811d91)
///   +0x38: Success byte
/// </summary>
public class InventoryGrabResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryGrabResponse;

    public long Coid { get; set; }
    public bool ItemGlobal { get; set; } = true;
    public byte InvType { get; set; } = 2;
    public byte GridY { get; set; }
    public int Count { get; set; } = 1;
    public bool Success { get; set; }
    /// <summary>0 = grab the whole object (client DoItemGrab(count)); 1 = split: client reduces the source by
    /// Count and creates a new object with coid <see cref="SplitCoid"/> + quantity Count on the cursor.</summary>
    public byte SplitFlag { get; set; }
    /// <summary>New object coid for the split-off portion (int64 @+0x28; client SetCOID reads *(__int64*)).</summary>
    public long SplitCoid { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.Write((ushort)Opcode);
        writer.Write((ushort)0);

        writer.BaseStream.Position = 0x08; writer.Write(Coid);
        writer.BaseStream.Position = 0x10; writer.Write((byte)(ItemGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x18; writer.Write(InvType);
        writer.Write(GridY);
        writer.BaseStream.Position = 0x1c; writer.Write(Count);
        writer.BaseStream.Position = 0x20; writer.Write(SplitFlag);
        // Split-off coid as a full int64 (low @+0x28, high @+0x2c = 0). Client reads *(__int64*)(pkt+0x28).
        writer.BaseStream.Position = 0x28; writer.Write(SplitCoid);
        writer.BaseStream.Position = 0x38; writer.Write((byte)(Success ? 1 : 0));
        writer.BaseStream.SetLength(0x39);
    }
}
