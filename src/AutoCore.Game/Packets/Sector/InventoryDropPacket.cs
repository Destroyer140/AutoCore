namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server inventory drop request (0x2036).
///
/// Wire layout verified against ALL three client senders in the ghidra cache:
///   - CWndInventory_SendDropPacket        @0x00860a50 (cargo bag window)
///   - FUN_008012f0                        (mod-UI local pre-place: cargo/locker)
///   - CWndModUI_SendDropOrHazardEquip     @0x00863430 (mod-UI hardpoint equip)
///
/// The client resolves the target cell ITSELF (CWndInventory_WidgetPixelToGridCell @0x0085f220 -&gt;
/// CVOGInventory_CanPlaceItem @0x00570840) and writes the already-validated cell on the wire:
///   +0x08 item_coid (i64)
///   +0x10 inv_subtype (u8, = item+0x168)
///   +0x18 col (u8)                            0xFF = "no cargo cell" (hardpoint equip)
///   +0x19 row (u8, = rowsPerPage*page+row)    0xFF = "no cargo cell"
///   +0x1a mode (u8)                           1=cargo, 2=hardpoint equip, 3=locker
///
/// NOTE: the earlier layout (grid_y@+0x11, grid_x@+0x12) was WRONG — those bytes are an
/// uninitialized 7-byte stack gap, which is why LMB drops landed in random cargo cells.
/// The server must honor (col,row) verbatim and must NOT re-decode pixels.
/// </summary>
public class InventoryDropPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryDrop;

    public long Coid { get; set; }

    /// <summary>item+0x168 — the item's own inventory subtype, NOT the drop target.</summary>
    public byte InvSubtype { get; set; }

    /// <summary>Client-resolved cargo column (wire +0x18). 0xFF (with Row=0xFF) = no cargo cell.</summary>
    public byte Col { get; set; }

    /// <summary>Client-resolved absolute cargo row = rowsPerPage*page+row (wire +0x19). 0xFF = no cargo cell.</summary>
    public byte Row { get; set; }

    /// <summary>Target inventory / mode (wire +0x1a): 1=cargo, 2=hardpoint equip, 3=locker.</summary>
    public byte Mode { get; set; }

    /// <summary>0xFF/0xFF sentinel (or mode 2) = hardpoint equip request, not a cargo placement.</summary>
    public bool IsHardpointEquip => (Col == 0xFF && Row == 0xFF) || Mode == 2;

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x08;
        Coid = reader.ReadInt64();
        reader.BaseStream.Position = 0x10;
        InvSubtype = reader.ReadByte();
        reader.BaseStream.Position = 0x18;
        Col = reader.ReadByte();
        Row = reader.ReadByte();
        Mode = reader.ReadByte();
    }
}
