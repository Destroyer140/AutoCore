namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Client→server object-data request (opcode 0x2011). Live-verified wire format (2026-07-06, breakpoint
/// on CVOGClient_SendGameplayPacket @0x807460): byte Global @+4, 3 bytes padding, int32 Coid @+8, 12
/// reserved/unused bytes. The client sends this - and keeps retrying roughly every 10s while unanswered -
/// when it references an object COID it doesn't have full data for.
/// </summary>
public class RequestObjectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.RequestObject;

    public bool Global { get; set; }
    public int Coid { get; set; }

    public override void Read(BinaryReader reader)
    {
        Global = reader.ReadBoolean();
        reader.BaseStream.Position += 3;
        Coid = reader.ReadInt32();
        reader.BaseStream.Position += 12;
    }
}
