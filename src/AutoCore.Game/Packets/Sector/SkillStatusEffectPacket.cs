namespace AutoCore.Game.Packets.Sector;

using AutoCore.Game.Constants;
using AutoCore.Game.Extensions;
using AutoCore.Game.Structures;

/// <summary>
/// SkillStatusEffect (0x2031), server->client: applies a skill's status effects to a target list.
/// The client resolves the skill CLIENT-LOCALLY by (SkillId, Level) from its skill catalog
/// (clonebase.wad; lookup CVOGSkillCatalog_Lookup @0x0054c570, global hash DAT_00b04734) and runs
/// CVOGSkill_ApplyOrSendSkillEffect -> CVOGSkill_ApplyStatusEffects per resolved target — including
/// the possessed vehicle (vtbl+0x214 target->vehicle; NOT gated by the veh+0x103 possession flag
/// that blocks ghost position). This is the server-triggerable speed lever for boost pads:
/// e.g. skill 973 "Speed Boost" (elem 0x2d fc=0.1, 5000ms) or 2048 "Afterburner" (elem 0x2b ->
/// live ApplyDrivingModifiers).
///
/// Wire layout (client struct offsets; opcode u32 @+0x00 is prepended by SendGamePacket):
///   +0x04 u16 Size = 0x58 + n*0x18, u16 pad
///   +0x08 i32 SkillId
///   +0x0c u16 Level, u16 pad
///   +0x10 u32 charge/heat-ish (retail builder: skill+0x14 - consumed; 0 is safe)
///   +0x14 u8  Status (0=success; 0x63 direct-damage path; 0x11 toggle-off; else error toast)
///   +0x18 f32x3 Direction
///   +0x24 u32 pad (dword idx 9, unwritten by the retail builder)
///   +0x28 TFID Caster (16b) — MUST resolve on the client via CVOGEntityList_ResolveTFID or the
///         apply branch is skipped; the player's own vehicle resolves with Global=false (v96 lesson)
///   +0x38 u8  CooldownFlag (0 = no cooldown bookkeeping)
///   +0x3c u32 optional param (0)
///   +0x40 target entries, STRIDE 0x18 (24b): TFID(16b) + u16 heat (applied via veh vtbl+0xac) +
///         u16 aux (written to veh+0x12e; retail echoes the target's current values) + 4b pad.
///         The 4b tail pad is REQUIRED: the client walks targets in 0x18 strides and only the
///         correct stride lands the terminator TFID on a boundary; omitting it => the terminator is
///         never recognized => infinite target loop => client FREEZE (observed v161, fixed v162).
///   terminator: TFID with coid = -1 (dword0 &amp; dword1 == 0xFFFFFFFF), global byte 0
/// Source: Net_HandleSkillStatusEffect_0x2031 @0x00811170 + builder @0x004d09a0 (wave 4/5 RE).
/// </summary>
public class SkillStatusEffectPacket : BasePacket
{
    public override GameOpcode Opcode => GameOpcode.SkillStatusEffect;

    public int SkillId { get; set; }
    public ushort Level { get; set; } = 1;

    /// <summary>pkt+0x10. In CVOGSkill_ApplyOrSendSkillEffect @0x51aa00: `if (pkt+0x10 &lt; 1)` →
    /// instant CVOGSkill_ApplyDamageToTarget (no lasting buff); `else` → build a DURATION status
    /// effect object (FUN_006061e0). MUST be &gt;= 1 for a persistent boost. Passed as the effect's
    /// duration/tick arg. (Grok wave5 called this "5000 for sustained"; verified it gates lasting vs
    /// instant — v162 sent 0 = instant = no visible buff.)</summary>
    public int Duration { get; set; } = 3000;

    public byte Status { get; set; } = 0;

    /// <summary>pkt+0x38. In ApplyOrSendSkillEffect: `== 0` → look the skill up on the CASTER's own
    /// skill list (vtbl+0x234; falls back to AddSkillToTree at LEVEL 0, which can fail); `!= 0` →
    /// `CVOGSkillCatalog_Lookup(skillId, packetLevel)` (global catalog, exact level — what a pad
    /// wants since the player doesn't own the skill). Default 1 (catalog path).</summary>
    public byte CooldownFlag { get; set; } = 1;

    public TFID Caster { get; set; }
    public List<(TFID Target, ushort Heat, ushort Aux)> Targets { get; } = new();

    public override void Write(BinaryWriter writer)
    {
        writer.Write((ushort)(0x58 + Targets.Count * 0x18)); // +0x04 size
        writer.Write((ushort)0);
        writer.Write(SkillId);                               // +0x08
        writer.Write(Level);                                 // +0x0c
        writer.Write((ushort)0);
        writer.Write(Duration);                              // +0x10 (>=1 => lasting status effect)
        writer.Write(Status);                                // +0x14
        writer.Write((byte)0);
        writer.Write((ushort)0);
        writer.Write(0f);                                    // +0x18 direction
        writer.Write(0f);
        writer.Write(0f);
        writer.Write(0u);                                    // +0x24 pad
        writer.WriteTFID(Caster);                            // +0x28
        writer.Write(CooldownFlag);                          // +0x38 (!=0 => catalog lookup)
        writer.Write((byte)0);
        writer.Write((ushort)0);
        writer.Write(0u);                                    // +0x3c

        foreach (var (target, heat, aux) in Targets)         // +0x40, stride 0x18
        {
            writer.WriteTFID(target);                        // 16b
            writer.Write(heat);                              // +0x10
            writer.Write(aux);                               // +0x12
            writer.Write(0u);                                // +0x14 tail pad -> 0x18 stride (REQUIRED)
        }

        writer.WriteTFID(-1L, false);                        // terminator (coid=-1, global=0)
    }
}
