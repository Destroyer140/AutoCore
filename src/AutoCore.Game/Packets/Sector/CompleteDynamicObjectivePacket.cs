namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client mission finish trigger (opcode 0x2070).
/// Client Net_HandleCompleteDynamicObjective_0x2070 (FUN_0080ff00) reads lookup id at packet+0x10
/// and passes it to CVOGMission_Finish, which walks char+0x548 comparing node+0x10.
/// Char-only GiveMission leaves bucket key = objective id (714 for m554), not mission id.
/// </summary>
public class CompleteDynamicObjectivePacket : BasePacket
{
    public const int LookupIdOffset = 16;

    public override GameOpcode Opcode => GameOpcode.CompleteDynamicObjective;

    /// <summary>Mission id for server logging only.</summary>
    public int MissionId { get; set; }

    /// <summary>Bucket lookup key written to packet+0x10. Falls back to MissionId when zero.</summary>
    public int ObjectiveId { get; set; }

    public override void Write(BinaryWriter writer)
    {
        var lookupId = ObjectiveId > 0 ? ObjectiveId : MissionId;
        writer.BaseStream.Position = LookupIdOffset;
        writer.Write(lookupId);
        writer.BaseStream.Position = LookupIdOffset + 4;
    }
}