namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client mission objective update (opcode 0x2071).
/// Layout matches client Net_HandleObjectiveState_0x2071 (FUN_00809460).
/// </summary>
public class ObjectiveStatePacket : BasePacket
{
    public const int BitmaskOffset = 16;
    public const int MissionIdOffset = 20;
    public const int ActiveObjectiveOffset = 24;
    public const int StateOffset = 28;
    public const int ProgressOffset = 32;
    public const int MaxProgressOffset = 36;
    public const int PayloadLength = MaxProgressOffset + 4;

    public override GameOpcode Opcode => GameOpcode.ObjectiveState;

    public const int SlotCount = 4;

    public uint ObjectiveBitmask { get; set; }
    public int MissionId { get; set; }
    public int ActiveObjectiveSequence { get; set; }
    public int State { get; set; }
    public int Progress { get; set; }
    public int MaxProgress { get; set; }

    /// <summary>
    /// The four dwords at +0x18..+0x24 are actually per-slot progress FLOATS, written into the
    /// client's char+0x55c progress record (record+4/+8/+0xc/+0x10) by FUN_00809460 and read back
    /// via MOVSS by each requirement's done-check (deliver done-check @0x610CF0 reads
    /// record + FirstStateSlot*4 + 4 and requires it &gt; 0.0). When <see cref="UseSlotProgress"/>
    /// is set, these floats are emitted instead of the legacy int fields above; legacy callers are
    /// unaffected.
    /// </summary>
    public float[] SlotProgress { get; } = new float[SlotCount];

    public bool UseSlotProgress { get; set; }

    public override void Write(BinaryWriter writer)
    {
        // Client FUN_00809460 reads from packet base (opcode at +0):
        //   +0x10 bitmask, +0x14 missionId, +0x18..+0x24 four per-slot progress floats.
        // Do NOT insert character coid — it shifts all fields and breaks mission lookup.
        writer.BaseStream.Position = BitmaskOffset;
        writer.Write(ObjectiveBitmask);
        writer.Write(MissionId);

        if (UseSlotProgress)
        {
            for (var i = 0; i < SlotCount; i++)
                writer.Write(SlotProgress[i]);
        }
        else
        {
            writer.Write(ActiveObjectiveSequence);
            writer.Write(State);
            writer.Write(Progress);
            writer.Write(MaxProgress);
        }

        writer.BaseStream.Position = Math.Max(writer.BaseStream.Position, PayloadLength);
    }
}