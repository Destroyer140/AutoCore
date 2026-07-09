namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client live "add item to cargo" (opcode 0x2047). Delivers a NEWLY-acquired item (loot / ground
/// pickup / grant) into the local player's cargo grid mid-session.
///
/// Layout VERIFIED against Net_HandleInventoryAddItem_0x2047 @0x008151a0 (Grok RE + QA decompile 2026-07-05):
///   [0x00..0x03] opcode 0x2047 (in payload; sent skipOpcode:true so the RPC does NOT prepend one)
///   [0x08..0x0f] item COID  — the item must ALREADY exist in the client GLOBAL entity list (the handler's
///                             LookupByCoid hardcodes global=1), so send the CreateSimpleObject that
///                             registers it with a GLOBAL TFID first, THEN this packet.
///   [0x12]       flagA (byte) — stack hint: 0 => always new placement (FUN_00945540 auto-place);
///                               !=0 AND the coid is already in cargo => AdjustStackByCoid. Use 0 for loot.
///   [0x14..0x17] count/quantity (int)
///   [0x18]       flagB (byte) — MUST be non-zero: the entire handler body is `if (packet+0x18 != 0)`, else
///                               it is a silent no-op.
/// No grid x/y is sent; the client auto-places via FindItemPlacement -> CVOGInventory_AddItem @0x571620
/// (footprint from clonebase +0x406/+0x407; cargo at vehicle+0x2b0).
/// </summary>
public class InventoryAddItemPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryAddItem; // 0x2047

    public long ItemCoid { get; set; }
    public byte FlagA { get; set; } = 0;   // 0 = new placement (loot default)
    public int Count { get; set; } = 1;
    public byte FlagB { get; set; } = 1;   // MUST be != 0 or the client no-ops

    public override void Write(BinaryWriter writer)
    {
        // Opcode lives in the payload at [0..3] (same framing as the other inventory response packets;
        // sent with skipOpcode:true). Fields then sit at their absolute wire offsets.
        writer.Write((ushort)Opcode); // [0..1] => buffer[0..3] = 0x00002047 (dispatcher switches on this)
        writer.Write((ushort)0);      // [2..3]
        writer.BaseStream.Position = 0x08; writer.Write(ItemCoid);
        writer.BaseStream.Position = 0x12; writer.Write(FlagA);
        writer.BaseStream.Position = 0x14; writer.Write(Count);
        writer.BaseStream.Position = 0x18; writer.Write(FlagB);
    }
}
