namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Game.Structures;

/// <summary>
/// Client→server NPC/world object use (opcode 0x2072).
/// Ghidra-verified layout (client senders CScreenActionView::DoClickInteraction @0x00916740 /
/// VOGClient::UseMissionObject @0x00930d70). After the dispatcher consumes the 4-byte opcode, the body is:
///   +0x00 unused (4 bytes, uninitialized client stack) |
///   +0x04 target object's OWN TFID { int64 Coid, bool Global, 7 pad } (copied from obj+0x160) |
///   +0x18 objectiveId (int32; the client's matched active-objective id, or -1/0xFFFFFFFF when none).
/// There is NO separate "useType" scalar — the earlier code read the coid's low dword at the wrong offset and
/// called it useType, and read the object's Global byte as "Target.Coid". See NpcInteractHandler history.
/// </summary>
public class UseObjectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.UseObject;

    /// <summary>The used object's own TFID (coid + global). Coid keys GetObjectByCoid; Global is authoritative.</summary>
    public TFID Target { get; set; } = new();

    /// <summary>The client's matched active-objective id for this use (-1 / 0xFFFFFFFF when none).</summary>
    public int ObjectiveId { get; set; }

    public override void Read(BinaryReader reader)
    {
        reader.BaseStream.Position += 4;   // +0x04 unused / client stack garbage
        Target = reader.ReadTFID();        // +0x08 Coid(i64), +0x10 Global(bool), +0x11..+0x17 pad
        ObjectiveId = reader.ReadInt32();  // +0x18 objective id (or -1)
    }
}
