namespace AutoCore.Game.Packets.Global;

using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using System.Linq;

/// <summary>
/// Server → client response to <see cref="ConvoyMissionsRequestPacket"/> (GameOpcode 0x8010).
/// Layout from client FUN_0080b7f0: character id at +8/+0xC, ushort count at +0x10, ushort[] at +0x18.
/// </summary>
public class ConvoyMissionsResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.ConvoyMissionsResponse;

    public long CharacterCoid { get; set; }
    public bool CharacterGlobal { get; set; }
    public List<int> MissionIds { get; set; } = [];

    public static ConvoyMissionsResponsePacket FromCharacter(Character character) =>
        new()
        {
            CharacterCoid = character.ObjectId.Coid,
            CharacterGlobal = character.ObjectId.Global,
            MissionIds = character.CurrentQuests.Select(q => q.MissionId).ToList()
        };

    public override void Write(BinaryWriter writer)
    {
        // Client FUN_0080b7f0 offsets (packet base incl. opcode):
        // +0x08/+0x0C character TFID halves, +0x10 ushort count, +0x18 ushort[] mission ids.
        writer.BaseStream.Position += 4;
        // Client @0x080b7f0 matches the member as a FULL int64: low@+0x08 AND high@+0x0C. +0x0C is the coid
        // HIGH dword (0 for real coids), NOT a global flag — writing CharacterGlobal(=1) there made the
        // high-dword compare (1==0) fail, so the member was never found and its mission list was dropped.
        // Write the coid as a full int64 (high=0). (int64 low/high seam — see convoy audit.)
        writer.Write(CharacterCoid);
        writer.Write((ushort)MissionIds.Count);
        foreach (var missionId in MissionIds)
            writer.Write((ushort)missionId);
    }
}