namespace AutoCore.Game.EntityTemplates;

/// <summary>
/// A <c>tCreatureEnhancement</c> row (wad.xml) — the enhancement-tier system that gives NPCs authentic
/// level/HP/attribute mods, elites and champions. Reverse-engineered from
/// <c>CVOGCreatureGenerator::ApplyEnhancement</c> @0x568250 and the 0x38-byte <c>SCreatureEnhancement</c>
/// struct. Enhancements are stored as a multimap keyed by <see cref="LevelAdjust"/>; a spawn's SIGNED
/// LevelOffset selects that tier and one row is chosen at random (SelectRandomEnhancement @0x5685e0).
/// </summary>
public class CreatureEnhancement
{
    public int Id;                 // IDCreatureEnhancement (struct +0x00)
    public float HPPercentage;     // rlHPPercentage      (+0x04) -> MaxHP *= this
    public int SkillArmor;         // IDSkillArmor (-1 = none)
    public short CombatAdjust;     // sinCombatAdjust     (+0x0c)
    public short PerceptionAdjust; // sinPerceptionAdjust (+0x0e)
    public short AttackRankAdjust; // sinAttackRankAdjust (+0x10) -> skill-level bonus (not wired yet)
    public byte TreasureRolls;     // tinTreasureRolls    (+0x14) -> extra loot rolls
    public short LevelAdjust;      // sinLevelAdjust      (+0x12) -> level +=; > 99 => elite
    public string Name;            // strName ("Tough", "Elite", ...)

    /// <summary>Client convention (ApplyEnhancement @0x568250: <c>if (99 &lt; sinLevelAdjust) IsElite = true</c>):
    /// an enhancement whose LevelAdjust exceeds 99 marks the creature elite/champion, and its effective
    /// level becomes <c>base - 100 + LevelAdjust</c> (so 105 => base+5 &amp; elite).</summary>
    public bool IsElite => LevelAdjust > 99;
}
