using TNL.Utils;

namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

public class GroupReactionCallPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.GroupReactionCall;

    private List<LogicStateChangePacket> Packets { get; } = new();

    public int PacketCount => Packets.Count;

    public bool AddPacket(LogicStateChangePacket packet)
    {
        if (Packets.Count == 255)
            return false;

        Packets.Add(packet);
        return true;
    }

    // VERIFIED (see AutoCore/Documentation/MISSION_DIALOG_CLIENT_ANALYSIS.md):
    // TNL RPC carries opcode 0x206C separately; buffer is bit-packed payload only (skipOpcode).
    // Client Net_ParseGroupReactionCall_Bitstream @ 0x6374F0 reads from RPC buffer byte 0.
    // Wire payload for opcode 0x206C (EMSG_Sector_MissionDialog) is bit-packed:
    // - count: 8 bits
    // - entries[count]:
    //   - entryType: 8 bits
    //   - if entryType == 1: u16 + f32
    //   - else: u19 + u64 + flag + flag (no byte alignment between fields)
    public override void Write(BinaryWriter writer)
    {
        var stream = new BitStream();
        stream.WriteInt((uint)(Packets.Count & 0xFF), 8);

        foreach (var packet in Packets)
        {
            stream.WriteInt((uint)packet.Type, 8);

            if (packet.Type == LogicStateChangeType.Variable)
            {
                stream.WriteInt((uint)(packet.VariableId & 0xFFFF), 16);
                stream.Write(packet.Value);
            }
            else if (packet.Type == LogicStateChangeType.Reaction)
            {
                // Client wire format (VERIFIED live 2026-07-07 via PackedPackets::unpackReactions @0x6374f0
                // + the Fetch wrapper FUN_004bb950): each entry is u19 reaction-coid, then the activator as an
                // INT64 coid (both u32s form one 64-bit coid at flat+0x18), then a GLOBAL flag byte (flat+0x20,
                // the hash table selector), then the SingleClientOnly flag. It is NOT "coid u32 + global u32".
                //
                // ROOT CAUSE of the dead boost pad: the old code wrote Global as the 2nd u32, which the client
                // reads as the coid's HIGH dword -> the search key became {coid, 1} and never matched the stored
                // {coid, 0}; and the real table-selector flag was hard-coded false -> the client searched the
                // LOCAL hash. Both only break GLOBAL objects, i.e. the player's own vehicle (the sole global
                // activator) -- every local-object reaction worked by luck (high dword 0 + local table). Live
                // proof: coid 170 was physically present in the global hash as a CVOGVehicle, yet Fetch returned
                // null because the wrapper searched for {170,1} in the local table.
                stream.WriteInt((uint)packet.ReactionCoid, 19);
                stream.WriteInt((uint)(packet.Activator.Coid & 0xFFFFFFFF), 32);   // activator coid, low 32
                stream.WriteInt((uint)((ulong)packet.Activator.Coid >> 32), 32);   // activator coid, high 32 (0 for real coids)
                stream.WriteFlag(packet.Activator.Global);                         // activator global -> hash-table selector
                stream.WriteFlag(packet.SingleClientOnly);
            }
            else
                throw new InvalidDataException($"Unknown LogicStateChangeType {packet.Type}!");
        }

        writer.Write(stream.GetBuffer(), 0, (int)stream.GetBytePosition());
    }
}
