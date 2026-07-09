namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;

/// <summary>
/// Server→client channel/progress bar (opcode 0x20AF). Client dispatcher FUN_0080be70 reads a byte
/// SubAction at packet+4: 0 = Cancel (looks up the stored objective/requirement, shows the requirement's
/// interrupt text, then hides the bar - FUN_007fe8d0), 1 = Show (reads ObjectiveCbid dword @+8 and
/// RequirementIndex byte @+0xc, resolves the objective's Nth requirement, verifies via RTTI it's a
/// UseItem requirement, and starts the bar using that requirement's ProgressTime field as the fill
/// duration in seconds - FUN_007fd850/FUN_007fb690). Two more SubActions (2, 3) exist client-side for a
/// different, live-entity/COID-keyed channel variant unrelated to mission objectives - not used here.
/// Natural completion (timer reaches zero) is handled entirely client-side; the server does not need to
/// send anything on success, only on cancel/interrupt.
/// </summary>
public class ProgressBarPacket : BasePacket
{
    public const int SubActionOffset = 4;
    public const int ObjectiveCbidOffset = 8;
    public const int RequirementIndexOffset = 12;

    public override GameOpcode Opcode => GameOpcode.ProgressBar;

    public bool Show { get; set; }
    public int ObjectiveCbid { get; set; }
    public byte RequirementIndex { get; set; }

    public override void Write(BinaryWriter writer)
    {
        writer.BaseStream.Position = SubActionOffset;
        writer.Write((byte)(Show ? 1 : 0));

        writer.BaseStream.Position = ObjectiveCbidOffset;
        writer.Write(ObjectiveCbid);
        writer.Write(RequirementIndex);
    }
}
