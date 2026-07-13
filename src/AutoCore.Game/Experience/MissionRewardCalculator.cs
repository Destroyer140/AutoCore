namespace AutoCore.Game.Experience;

using System;
using AutoCore.Game.Mission;

/// <summary>
/// Mission-completion XP + credit (Clink) reward amounts. A mission's turn-in reward is NOT
/// <see cref="MissionObjective.XP"/>/<see cref="MissionObjective.Credits"/> (those are 0 for turn-in
/// objectives) — it is index-driven: the objective's XPIndex/CreditsIndex scaled through quest level tables,
/// matching the client's own reward math (FUN_0059DF20 for credits). Adopted from floppypancakes4u's
/// ExperienceService; the Default* sample tables reproduce retail values with NO wad tables loaded, so the
/// "Completion Rewards: 8" grant works at first light. Verified: Final Exam 3037 seq1
/// (CreditsIndex=5, CreditScaler=2.36, XPIndex=8, XPScaler=2.7, TargetLevel=1) -> 8 Clink, 675 XP.
/// </summary>
public static class MissionRewardCalculator
{
    private const float MissionRoundBias = 0.5001f;

    /// <summary>
    /// floor(LevelSpan(TargetLevel) * XPBalanceScaler * tQuestXPLookup[XPIndex] * XPScaler + 0.5001).
    /// Falls back to the static <see cref="MissionObjective.XP"/> when XPIndex==0.
    /// </summary>
    public static int ComputeMissionXp(Mission mission, MissionObjective objective)
    {
        if (mission == null || objective == null)
            return 0;

        var frac = QuestXpFrac(objective.XPIndex);
        if (frac <= 0f && objective.XP != 0 && objective.XPIndex == 0)
            return objective.XP;

        var spanMult = objective.XPBalanceScaler * frac * objective.XPScaler;
        if (spanMult <= 0f)
            return 0;

        var levelSpan = LevelSpan(Math.Max(1, (int)mission.TargetLevel));
        if (levelSpan <= 0)
            return 0;

        return (int)Math.Floor(levelSpan * spanMult + MissionRoundBias);
    }

    /// <summary>
    /// ceil(CreditScaler * tQuestCreditsLookup[CreditsIndex] * tQuestBaseCredits[TargetLevel]).
    /// Falls back to the static <see cref="MissionObjective.Credits"/> when CreditsIndex==0.
    /// </summary>
    public static int ComputeMissionCredits(Mission mission, MissionObjective objective)
    {
        if (mission == null || objective == null)
            return 0;

        var frac = QuestCreditsFrac(objective.CreditsIndex);
        if (frac <= 0f && objective.Credits != 0 && objective.CreditsIndex == 0)
            return objective.Credits;

        var baseCredits = QuestBaseCredits(Math.Max(1, (int)mission.TargetLevel));
        if (baseCredits <= 0 || frac <= 0f)
            return 0;

        var raw = objective.CreditScaler * frac * baseCredits;
        return raw <= 0f ? 0 : (int)Math.Ceiling(raw);
    }

    /// <summary>XP required to advance FROM the previous level TO this one (tExperienceLevel deltas).</summary>
    private static int LevelSpan(int level)
    {
        if (level <= 1)
            return (int)RetailThreshold(1);

        var span = (int)RetailThreshold(level) - (int)RetailThreshold(level - 1);
        return span < 0 ? 0 : span;
    }

    // --- Retail sample tables (from ExperienceService Default*; used until the wad tables are loaded). ---

    /// <summary>tExperienceLevel cumulative XP thresholds by level.</summary>
    private static uint RetailThreshold(int level) => level switch
    {
        <= 0 => 0,
        1 => 1000,
        2 => 3300,
        3 => 5600,
        4 => 8800,
        5 => 12000,
        6 => 16000,
        7 => 20000,
        8 => 26000,
        9 => 32000,
        10 => 39000,
        _ => (uint)(1000 + (level - 1) * 2500),
    };

    /// <summary>tQuestXPLookup.rlLevelXP by XPIndex.</summary>
    private static float QuestXpFrac(int index) => index switch
    {
        1 => 0.02f,
        2 => 0.04f,
        3 => 0.06f,
        4 => 0.08f,
        5 => 0.10f,
        6 => 0.15f,
        7 => 0.20f,
        8 => 0.25f,
        9 => 0.30f,
        _ => 0f,
    };

    /// <summary>tQuestCreditsLookup.rlLevelCredits by CreditsIndex.</summary>
    private static float QuestCreditsFrac(int index) => index switch
    {
        1 => 0.2f,
        2 => 0.4f,
        3 => 0.6f,
        4 => 0.8f,
        5 => 1.0f,
        6 => 1.2f,
        7 => 1.4f,
        8 => 1.6f,
        9 => 1.8f,
        10 => 2.0f,
        _ => 0f,
    };

    /// <summary>tQuestBaseCredits.intBaseCredits by TargetLevel.</summary>
    private static int QuestBaseCredits(int targetLevel) => targetLevel switch
    {
        <= 0 => 0,
        1 => 3,
        2 => 10,
        3 => 16,
        4 => 25,
        5 => 34,
        6 => 47,
        7 => 59,
        8 => 78,
        9 => 97,
        _ => 3 + Math.Max(0, targetLevel - 1) * 10,
    };
}
