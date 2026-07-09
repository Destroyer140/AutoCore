namespace AutoCore.Game.Packets.Sector;

using System.IO;
using AutoCore.Game.Constants;

/// <summary>
/// LMB drop wait-clear ack: TNL RPC must be 0x2037 (client waits on 0x2036 drop), but payload
/// opcode at [0..3] is 0x203B so Net_HandleInventoryDropResponse @0x813730 clears +0xb6 and
/// returns @0x813bca without staging/cargo AddItem (no toast @0x813b70).
/// </summary>
public class InventoryDropWaitClearPacket : BasePacket
{
    /// <summary>TNL RPC routing — client drop handler registration.</summary>
    public override GameOpcode Opcode => GameOpcode.InventoryDropResponse;

    public long Coid { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // Payload opcode (handler reads *unaff_EBX before InvType/AddItem logic).
        writer.Write((ushort)GameOpcode.InventoryDropMMResponse);
        writer.Write((ushort)0);

        writer.BaseStream.Position = 0x08;
        writer.Write(Coid);
        writer.BaseStream.SetLength(0x31);
    }
}
