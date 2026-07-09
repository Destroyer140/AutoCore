namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server inventory equip request (0x203C).
/// Layout: item COID at +8, item global flag at +10. Slot is inferred server-side from item type
/// (client equip response handler also routes by clone-base type, not a request slot index).
/// </summary>
public class InventoryEquipPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventoryEquip; // 0x203C

    public long ItemCoid { get; set; }
    public bool ItemGlobal { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x08; // wire +0x08
        ItemCoid = reader.ReadInt64();
        ItemGlobal = reader.ReadByte() != 0; // wire +0x10
    }
}
