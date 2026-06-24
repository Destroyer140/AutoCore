namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Game.Structures;

/// <summary>
/// Client→server mission dialog OK/accept (opcode 0x206E).
/// Client dialog UI sets opcode 0x206E on OK (FUN_008abd70).
/// Retail client 0x206E payload (28 bytes, opcode stripped by TNL handler):
///   missionId(i32) + accepted(bool) + pad(3) + pad(4) + npc TFID(16).
/// Both OK (turn-in) and Accept (offer) send accepted=false; missionId identifies the choice.
/// </summary>
public class MissionDialogResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.MissionDialogResponse;

    public int MissionId { get; set; }
    public bool Accepted { get; set; }
    public TFID MissionGiver { get; set; } = new();

    public override void Read(BinaryReader reader)
    {
        MissionId = reader.ReadInt32();
        Accepted = reader.ReadBoolean();
        reader.BaseStream.Position += 3;
        reader.BaseStream.Position += 4;
        MissionGiver = reader.ReadTFID();
    }
}