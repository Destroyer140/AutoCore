namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Diagnostics;
using AutoCore.Game.Extensions;

/// <summary>
/// Opcode 0x2013 — Net_HandleSpawnObject @ 0x0080af70 (MCP-verified).
/// S→C CreateCreature. Client <c>Client_PacketDispatch</c> → <c>FUN_0080af70</c>.
/// <c>CoidCurrentVehicle</c> at client +0xF8 drives <c>Creature::SetVehicle</c> in
/// <c>CVOGCreature_PostCreateFromPacket</c> when the vehicle already exists.
///
/// Default (bare) wire is the 212-byte CreateSimpleObject layout — byte-identical to comb-r2. The
/// extended 288-byte (0x120) body is only written when <see cref="WireIsolationLevers.EnableCreateCreatureExtended"/>
/// is on (default OFF); see the // [ADOPTION GATE] at the top of <see cref="Write"/>.
/// </summary>
public class CreateCreaturePacket : CreateSimpleObjectPacket
{
    public override GameOpcode Opcode => GameOpcode.CreateCreature;

    /// <summary>Client offset of EnhancementId (includes root opcode).</summary>
    public const int ClientEnhancementIdOffset = 0xD8;

    /// <summary>Client offset of DoesntCountAsSummon bool (includes root opcode).</summary>
    public const int ClientDoesntCountAsSummonOffset = 0xF0;

    /// <summary>Client offset of vehicle COID for SetVehicle (includes root opcode).</summary>
    public const int ClientVehicleCoidOffset = 0xF8;

    /// <summary>Client offset of Level as uint32 (includes root opcode).</summary>
    public const int ClientLevelOffset = 0x114;

    /// <summary>
    /// Fixed size including root opcode. Covers through level (+0x114) + elite pad.
    /// Ghost nest buffer is larger (0x930); game-packet path only needs these fields.
    /// </summary>
    public const int ClientCreateCreatureSize = 0x120;

    /// <summary>Body size without root opcode (Write() payload only).</summary>
    public const int BodySize = ClientCreateCreatureSize - 4;

    public int EnhancementId { get; set; } = -1;
    public long CoidCurrentVehicle { get; set; } = -1;
    public byte Level { get; set; } = 1;
    public bool DoesntCountAsSummon { get; set; }
    public bool IsElite { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // [ADOPTION GATE] Default OFF → emit the bare 212-byte CreateSimpleObject body (comb-r2 shipping
        // wire). Delete this guard once the 288-byte layout is live-validated (PHASE 3).
        if (!WireIsolationLevers.EnableCreateCreatureExtended)
        {
            base.Write(writer);
            return;
        }

        var bodyStart = writer.BaseStream.Position;

        // CreateSimpleObject body is 212 bytes → client +0xD8 with root opcode.
        base.Write(writer);

        writer.Write(EnhancementId); // client +0xD8
        writer.Write(-1); // +0xDC
        writer.Write(-1); // +0xE0
        writer.Write(-1); // +0xE4
        writer.Write(-1); // +0xE8
        writer.Write(-1); // +0xEC
        writer.Write(DoesntCountAsSummon); // +0xF0
        writer.WriteZeros(7); // +0xF1..0xF7
        writer.Write(CoidCurrentVehicle); // +0xF8
        writer.WriteZeros(0x114 - 0x100); // +0x100..0x113
        writer.Write((int)Level); // +0x114
        writer.Write(IsElite); // +0x118

        var written = (int)(writer.BaseStream.Position - bodyStart);
        var pad = PadBytesNeeded(written, BodySize);
        if (pad > 0)
            writer.WriteZeros(pad);
    }

    /// <summary>How many zero bytes to append so body length equals <paramref name="bodySize"/>.</summary>
    internal static int PadBytesNeeded(int written, int bodySize)
    {
        if (written > bodySize)
            throw new InvalidOperationException(
                $"CreateCreature body wrote {written} bytes; expected {bodySize}.");
        return bodySize - written;
    }
}
