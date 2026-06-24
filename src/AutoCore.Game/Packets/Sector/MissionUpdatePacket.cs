namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client mission add/remove (opcode 0x205B).
/// Client handler: Net_HandleMissionUpdate_0x205b @ 0x00809550.
/// Creates mission stub via CVOGMission_CreateStub when mission not yet known.
/// </summary>
public class MissionUpdatePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.UnlockRegion;

    public int MissionId { get; set; }
    public bool AddMission { get; set; } = true;
    public uint ObjectiveBitmask { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // Client Net_HandleMissionUpdate_0x205b reads from packet base (incl. opcode):
        // +0x04 missionId, +0x08 add/remove flag, +0x0C objective bitmask.
        writer.Write(MissionId);
        writer.Write(AddMission ? (byte)1 : (byte)0);
        writer.BaseStream.Position += 3;
        writer.Write(ObjectiveBitmask);
    }
}