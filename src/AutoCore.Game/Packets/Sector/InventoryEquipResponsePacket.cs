namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Server-&gt;client EQUIP approval/swapped response (opcode 0x203C).
/// Layout verified from Net_HandleInventoryEquipResponse_0x203c @0x813f40.
/// Sent with skipOpcode:true (opcode prepended by TNL RPC).
/// Payload offsets:
///   0x00..0x03: Opcode (0x203C) + padding (written by Write)
///   0x08..0x0f: ItemCoid
///   0x10: ItemGlobal
///   0x18..0x1f: CharCoid  -- NOTE: same as unequip 0x203E: client calls LookupByCoid(+0x18).GetActiveVehicle
///                            (0x004bafe0 @ Net_HandleInventoryEquipResponse_0x203c). CVOGCharacter clone-base
///                            GetActiveVehicle is a stub (returns 0 -> destroy branch); CVOGVehicle returns the
///                            vehicle (-> clean equip branch). For vehicle-mounted modules this MUST be the
///                            VEHICLE coid, not the character coid.
///   0x20: CharGlobal       -- hash selector for the coid above (vehicle is global)
///   0x28..0x2f: SwappedItemCoid
///   0x38: SwappedItemGlobal / HasSwappedItem
///   0x39: SwappedItemX
///   0x3a: SwappedItemY
///   0x3b: SwappedItemInvType
/// </summary>
public class InventoryEquipResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryEquip; // 0x203C

    public long ItemCoid { get; set; }
    public bool ItemGlobal { get; set; }
    public long CharCoid { get; set; }
    public bool CharGlobal { get; set; }
    public bool IsFromSector { get; set; } // Unused by client in this packet

    // Swapped item fields:
    public long SwappedItemCoid { get; set; } = -1;
    public bool SwappedItemGlobal { get; set; }
    public byte SwappedItemX { get; set; }
    public byte SwappedItemY { get; set; }
    public byte SwappedItemInvType { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // The opcode MUST be in the payload at [0..3] — the RPC does NOT prepend it for these packets.
        writer.Write((ushort)Opcode); // [0..1]
        writer.Write((ushort)0);      // [2..3]

        writer.BaseStream.Position = 0x08; writer.Write(ItemCoid);
        writer.BaseStream.Position = 0x10; writer.Write((byte)(ItemGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x18; writer.Write(CharCoid);
        writer.BaseStream.Position = 0x20; writer.Write((byte)(CharGlobal ? 1 : 0));

        // Swapped item fields:
        writer.BaseStream.Position = 0x28; writer.Write(SwappedItemCoid);
        writer.BaseStream.Position = 0x38; writer.Write((byte)(SwappedItemGlobal ? 1 : 0));
        writer.BaseStream.Position = 0x39; writer.Write(SwappedItemX);
        writer.BaseStream.Position = 0x3a; writer.Write(SwappedItemY);
        writer.BaseStream.Position = 0x3b; writer.Write(SwappedItemInvType);
    }
}
