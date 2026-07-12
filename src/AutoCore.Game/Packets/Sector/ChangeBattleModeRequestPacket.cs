namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Client→server 0x20BB (EMSG_Sector_ChangeBattleMode_Request) — the player selected a Combat/Battle Mode
/// button. Client VOGClient::DoBattleMode @0x93a3d0 sends {opcode@+0, gap@+4, char coid low@+8/high@+0xc,
/// mode INDEX byte@+0x10}; index 0/1/2 selects one of the class's 3 modes, 0xFF(-1) clears. The dispatch
/// consumes the 4-byte opcode first, so Read starts at +4 (identical layout to ChangeCombatModeRequest).
/// </summary>
public class ChangeBattleModeRequestPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.ChangeBattleModeRequest;

    public long CharacterCoid { get; set; }
    public byte Mode { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position += 4;

        CharacterCoid = reader.ReadInt64();
        Mode = reader.ReadByte();

        reader.BaseStream.Position += 7;
    }
}
