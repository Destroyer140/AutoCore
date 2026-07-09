namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client UNEQUIP drive (opcode 0x203E).
/// Layout verified from Net_HandleInventoryUnequipResponse_0x203e @0x813bf0.
/// Sent with skipOpcode:true (opcode prepended by TNL RPC).
/// Payload offsets:
///   0x00..0x03: Opcode (0x203E) + padding (written by Write)
///   0x08..0x0f: ItemCoid
///   0x10: ItemGlobal
///   0x18..0x1f: CharCoid  -- NOTE: the client looks this coid up and calls GetActiveVehicle on it
///                            (LookupByCoid(+0x18).vtbl[0x1d4] @0x004bafe0). A CVOGCharacter's clone-base
///                            GetActiveVehicle is a stub (returns 0 -> destroy branch -> AV); the CVOGVehicle's
///                            returns the vehicle (-> clean cargo branch). For vehicle-mounted modules this
///                            field MUST carry the VEHICLE coid, not the character coid.
///   0x20: CharGlobal       -- global/local hash selector for the coid above (vehicle is global)
///   0x28: CargoX
///   0x29: CargoY
///   0x2a: TargetInvType (0=sync-only after 0x2037, 1=cargo AddItem, 3=locker)
/// </summary>
public class InventoryUnequipResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryUnequip; // 0x203E

    public long ItemCoid { get; set; }
    public bool ItemGlobal { get; set; }
    public long CharCoid { get; set; }
    public bool CharGlobal { get; set; }
    public byte CargoX { get; set; }
    public byte CargoY { get; set; }
    public byte TargetInvType { get; set; } = 1; // 1 = cargo, 3 = locker

    public override void Write(BinaryWriter writer)
    {
        // The opcode MUST be in the payload at [0..3] — the RPC does NOT prepend it for these packets.
        // Proven live: with the opcode present (Gemini's framing) the client handler @0x813bf0 is reached;
        // with it removed (v111) the dispatcher reads opcode=0 and never routes to 0x203E. Fields then sit
        // at absolute offsets (handler reads ESI+8 = coid, +0x10 global, +0x18 char, +0x20 char-global).
        writer.Write((ushort)Opcode); // [0..1] => buffer[0..3] = 0x0000203E (dispatcher switches on this)
        writer.Write((ushort)0);      // [2..3]
        writer.BaseStream.Position = 0x08; writer.Write(ItemCoid);
        writer.BaseStream.Position = 0x10; writer.Write((byte)(ItemGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x18; writer.Write(CharCoid);
        writer.BaseStream.Position = 0x20; writer.Write((byte)(CharGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x28; writer.Write(CargoX);
        writer.Write(CargoY);
        writer.Write(TargetInvType);
    }
}
