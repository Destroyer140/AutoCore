namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client mission fail/remove (opcode 0x20B2).
/// Client FUN_0080b100 reads missionId at packet+0x10 (same offset as 0x2070).
/// </summary>
public class FailMissionPacket : BasePacket
{
    public const int MissionIdOffset = 16;

    public override GameOpcode Opcode => GameOpcode.FailMission;

    public int MissionId { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.BaseStream.Position = MissionIdOffset;
        writer.Write(MissionId);
        writer.BaseStream.Position = MissionIdOffset + 4;
    }
}
