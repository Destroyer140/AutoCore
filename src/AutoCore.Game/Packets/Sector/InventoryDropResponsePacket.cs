namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client inventory drop response (0x2037). Net_HandleInventoryDropResponse @0x813730.
/// Payload opcode at [0..3] required (sector RPC framing). Verified disasm:
///   +0x08..+0x0f: ItemCoid (CVOGEntityList_ResolveTFID @0x004bb950, global @+0x10)
///   +0x18: GridX byte for CVOGInventory_AddItem @0x00571620
///   +0x19: GridY byte
///   +0x1a: InvType (1=cargo via char+0x250→veh+0x2b0, 3=locker char+0xcbc, 5=staging char+0xce0, 6=trade)
///   +0x22: Success byte (zero → early fail @0x0081375b)
///   +0x23: Swap flag byte (1 → the swap branch below)
/// SWAP branch (Swap==1): the client finds the displaced occupant via CVOGInventory::GetInventoryItemFromCOID
/// @0x571010, which matches item+0x160==coid_lo (@+0x28) AND item+0x164==coid_hi (@+0x2c). +0x2c is the coid's
/// HIGH 32 bits (0 for every real coid), NOT a global flag — so write the occupant coid as a full int64 @+0x28.
/// Sub-mode byte @+0x38 MUST be 0 (non-zero = the stack-concatenate path). The dropped item is the TFID already
/// at +0x08 (coid i64, global @+0x10 — both player modules are global via SetCoid(coid,true)).
/// </summary>
public class InventoryDropResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryDropResponse;

    public long Coid { get; set; }
    public bool ItemGlobal { get; set; } = true;
    public byte GridX { get; set; }
    public byte GridY { get; set; }
    public byte InvType { get; set; } = 1; // cargo (drop handler invType 1 → vehicle+0x2b0)
    public bool Success { get; set; }
    public bool Swap { get; set; }
    public long SwapCoid { get; set; }
    public bool SwapGlobal { get; set; } = true;
    /// <summary>Swap sub-mode (byte@+0x38): false = true swap (occupant→cursor); true = concatenate — the client
    /// merges the cursor item into the occupant (AddItem @0x513eb0) and destroys the cursor. Recombines stacks.</summary>
    public bool SwapConcatenate { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.Write((ushort)Opcode);
        writer.Write((ushort)0);

        writer.BaseStream.Position = 0x08; writer.Write(Coid);
        writer.BaseStream.Position = 0x10; writer.Write((byte)(ItemGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x18; writer.Write(GridX);
        writer.Write(GridY);
        writer.BaseStream.Position = 0x1a; writer.Write(InvType);
        writer.BaseStream.Position = 0x22; writer.Write((byte)(Success ? 1 : 0));
        writer.BaseStream.Position = 0x23; writer.Write((byte)(Swap ? 1 : 0));

        if (Swap)
        {
            // TRUE-SWAP layout (@0x813730 swap branch): the client finds the displaced occupant via
            // GetInventoryItemFromCOID @0x571010, which matches item+0x160==coidLo (@+0x28) AND
            // item+0x164==coidHi (@+0x2c). +0x2c is the coid HIGH dword (0 for every real coid), NOT a global
            // flag (the report mislabeled it). Writing the global (1) there made the client search for coid
            // 0x1_xxxxxxxx, miss, toast "Swapped Item didn't exist", and DESTROY the dragged item — so write
            // the full int64 coid (low @+0x28, high @+0x2c=0). The client then removes the occupant, adds the
            // DROPPED item (TFID @+0x08) at (GridX,GridY), and floats the occupant on the cursor. Sub-mode byte
            // @+0x38 must be 0 (non-zero = the concatenate/merge path).
            writer.BaseStream.Position = 0x28; writer.Write(SwapCoid); // int64: low @+0x28, high @+0x2c (=0)
            // Sub-mode @+0x38: 0 = true swap (occupant->cursor); 1 = concatenate (client merges the cursor item
            // into the occupant via AddItem @0x513eb0 + destroys the cursor) — recombine of same-CBID stacks.
            writer.BaseStream.Position = 0x38; writer.Write((byte)(SwapConcatenate ? 1 : 0));
            writer.BaseStream.SetLength(0x39);
        }
        else
        {
            // Non-swap: keep the prior (live-verified) placement layout untouched.
            writer.BaseStream.Position = 0x28; writer.Write(SwapCoid);
            writer.BaseStream.Position = 0x30; writer.Write((byte)(SwapGlobal ? 1 : 0));
            writer.BaseStream.SetLength(0x31);
        }
    }
}
