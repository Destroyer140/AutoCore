namespace AutoCore.Game.Packets.Global;

using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Structures;

/// <summary>
/// Server → client solo/party convoy snapshot (GameOpcode 0x800D).
/// Client FUN_008119c0 reads through +0x350; FUN_008e8c00 uses +0x48 + i*0xC4 member UI blocks.
/// Total wire size including opcode: 0x354 bytes (truncation AV-crashes @ 0x811BAC).
/// </summary>
public class ConvoyFullInfoPacket : BasePacket
{
    public const int MemberSlots = 4;
    public const int EmptyMemberCoid = -1;
    /// <summary>Full packet size incl. opcode int32 (client param_2 base).</summary>
    public const int TotalWireBytes = 0x354;

    public override GameOpcode Opcode => GameOpcode.ConvoyFullInfo;

    public TFID ConvoyId { get; set; }
    public TFID[] Members { get; set; } = new TFID[MemberSlots];
    public byte LeaderSlot { get; set; }

    public static ConvoyFullInfoPacket CreateSolo(Character character)
    {
        var id = character.ObjectId;
        var members = new TFID[MemberSlots];
        members[0] = id;
        for (var i = 1; i < MemberSlots; i++)
            members[i] = new TFID(EmptyMemberCoid, false);

        return new ConvoyFullInfoPacket
        {
            ConvoyId = id,
            Members = members,
            LeaderSlot = 0
        };
    }

    public override void Write(BinaryWriter writer)
    {
        // Opcode at +0x00 from SendGamePacket; payload fields align at +0x08 after reserved dwords.
        writer.BaseStream.Position += 4;

        writer.Write((int)(ConvoyId.Coid & 0xFFFFFFFF));
        writer.Write(ConvoyId.Global ? 1 : 0);

        for (var i = 0; i < MemberSlots; i++)
        {
            var member = Members[i];
            if (member.Coid == EmptyMemberCoid)
            {
                writer.Write(-1);
                writer.Write(-1);
            }
            else
            {
                writer.Write((int)(member.Coid & 0xFFFFFFFF));
                writer.Write(member.Global ? 1 : 0);
            }
        }

        // Leader slot @ +0x30
        writer.BaseStream.Position = 0x30;
        writer.Write(LeaderSlot);

        // Zero-fill per-member UI blocks (+0x48 .. +0x353) and footer dwords @ +0x344
        while (writer.BaseStream.Position < TotalWireBytes)
            writer.Write((byte)0);
    }
}