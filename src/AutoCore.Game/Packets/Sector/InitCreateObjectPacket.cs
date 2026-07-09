namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Opcode 0x20B7 — promotes a stream-loaded .fam object into sector reaction hashes.
/// MCP: Net_HandleInitCreateObject @ 0x00808830; uses *(client+0xE04) as sector map pointer.
/// flag@+4: 1 → FUN_004de550 → FUN_004dbef0 inserts into *(sector+0xE8F4); 0x206C reads *(sector+0xE4E8) context.
/// flag@+4: 0 → FUN_004db8b0 activates/inserts into *(sector+0xE5C0) stream hash.
/// v42+ sends flag=0 then flag=1 per COID. v43+ adds 0x2012 spawn fallback when e5c0 empty on client.
/// </summary>
public class InitCreateObjectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.InitCreateObject;

    /// <summary>Non-zero → FUN_004de550 (retail path). Zero → FUN_004db8b0 (wrong hash for 0x206C).</summary>
    public byte RegisterExisting { get; set; }

    /// <summary>Only consulted when <see cref="RegisterExisting"/> is 0 (FUN_004db8b0 activate path).</summary>
    public byte ActivateMode { get; set; }

    public int Coid { get; set; }
    public int GlobalPart { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // Wire layout matches 16-byte retail alloc @ FUN_00606790 (opcode written separately @ +0):
        // +4 flag, +5 activate, +8 coid, +0xC globalPart
        writer.Write(RegisterExisting != 0 ? (byte)1 : (byte)0);
        writer.Write(ActivateMode);
        writer.BaseStream.Position += 2;
        // Client @0x00808830 reads *(__int64*)(pkt+8) — a full int64 coid, so +0x0C is the coid HIGH dword
        // (must be 0), not a "global part". Write the coid as int64 to remove the latent low/high trap; all
        // callers pass globalPart=0 today so this is byte-identical. (int64 low/high seam — see convoy audit.)
        writer.Write((long)Coid);
    }
}