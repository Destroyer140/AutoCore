namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server inventory unequip request (0x203E).
/// Layout (byte-verified from the send in CWndHardpoint::UnequipItem @0x862c00): item COID at +0x08 (i64,
/// from item+0x160/+0x164), item global flag at +0x10 (item+0x168), cargo X at +0x28, cargo Y at +0x29
/// (`MOV [ESP+0x38],AL` / `[ESP+0x39],CL` after the buffer PUSH). The earlier +0x2C/+0x2D read hit an
/// uninitialized stack gap, so the player's chosen unequip cell was never honored (M-1).
/// </summary>
public class InventoryUnequipPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryUnequip; // 0x203E

    public long ItemCoid { get; set; }
    public bool ItemGlobal { get; set; }
    public byte CargoX { get; set; }
    public byte CargoY { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x08; // wire +0x08
        ItemCoid = reader.ReadInt64();
        ItemGlobal = reader.ReadByte() != 0; // wire +0x10
        reader.BaseStream.Position = 0x28; // wire +0x28 (client writes cargoX@+0x28, cargoY@+0x29)
        CargoX = reader.ReadByte();
        CargoY = reader.ReadByte();
    }
}
