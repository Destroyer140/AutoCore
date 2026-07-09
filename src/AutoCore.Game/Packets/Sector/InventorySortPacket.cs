namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// Client-&gt;server inventory reorganize (opcode 0x204A), sent FIRE-AND-FORGET after the client has
/// ALREADY reorganized its local grid (CVOGInventory::ISortInventory / CollapseStacks + ReloadInventory) —
/// there is no response; the server must REPLICATE the operation to stay in sync.
///
/// Wire (verified via disasm — CDlgInventory::SortInventoryByType @0x8c30ad and CollapseStacks @0x8c2f50,
/// both SendToServer_Sector with len=8):
///   +0x00..+0x03: opcode 0x204a (dword)
///   +0x04:        inventory page (byte, from char+0x50c)
///   +0x05:        MODE byte — 1=SortByType, 2=SortBySize, 0xFF=CollapseStacks
///   +0x06:        flag byte (sort direction for the sorts; 0x00 for collapse)
///
/// Only CollapseStacks (0xFF) changes stack quantities / deletes stacks, so only it can desync the server
/// (the reported data-loss: client shows a merged stack, server still holds the originals). SortByType/Size
/// merely REPOSITION items, and grabs are coid-based, so their desync is harmless + self-heals on reload.
/// </summary>
public class InventorySortPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InventorySort; // 0x204A

    public const byte ModeSortByType = 1;
    public const byte ModeSortBySize = 2;
    public const byte ModeCollapse = 0xFF;

    public byte Page { get; set; }
    public byte Mode { get; set; }
    public byte Flag { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position = 0x04;
        Page = reader.ReadByte(); // +0x04
        Mode = reader.ReadByte(); // +0x05
        Flag = reader.ReadByte(); // +0x06
    }
}
