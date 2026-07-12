namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client 0x20BC (EMSG_Sector_ChangeBattleMode_Response). Client
/// Process_EMSG_Sector_ChangeBattleMode_Response @0x8089a0 reads {char coid low@+8/high@+0xc, mode index
/// byte@+0x10, success byte@+0x11}; if success != 0 and the coid matches the local char it calls
/// ChangeBattleMode(index) (self-casts the mode skill + refreshes the HUD). With the 4-byte opcode written
/// first, this Write lands coid@+8, mode@+0x10, success@+0x11 (identical layout to ChangeCombatModeResponse).
/// </summary>
public class ChangeBattleModeResponsePacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.ChangeBattleModeResponse;

    public long CharacterCoid { get; set; }
    public byte Mode { get; set; }
    public bool Success { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.BaseStream.Position += 4;

        writer.Write(CharacterCoid);
        writer.Write(Mode);
        writer.Write(Success);

        writer.BaseStream.Position += 6;
    }
}
