namespace AutoCore.Game.Mission;

using AutoCore.Game.Managers;

/// <summary>
/// R7 Stage 0 — single source of truth for the tutorial mission chain. These ids were previously DUPLICATED as
/// private consts in both NpcInteractHandler and TNLConnection.Missions; both now consume this profile.
///
/// The values are the map-707 (Ark Bay) tutorial. Later R7 stages will data-drive <see cref="StarterMissionId"/> and
/// <see cref="StarterTurnInObjectiveId"/> from the map's on-load GiveMission reaction (gv1) and the starter mission's
/// first objective, so the profile becomes per-map. The follow-up chain STAYS authored on purpose: the 554->3032 hop
/// is script-gated in retail and is NOT recoverable from ReqMissionId (554 actually unlocks retail 653 "Tighten Up!",
/// not 3032). See data/re_reports/r7_tutorial_hardcode_report.md.
///
/// Consts are compile-time (usable in case labels); the chain maps are static readonly (used only via TryGetValue).
/// </summary>
public static class TutorialMissionProfile
{
    /// <summary>The map-load-granted starter mission — 554 "New Day Dawning!" on Ark Bay (707).</summary>
    public const int StarterMissionId = 554;

    /// <summary>
    /// Shipped fallback for the starter mission's turn-in objective id (714 = mission 554's seq0 objective on 707).
    /// The client echoes this value in the mission-id wire slot on turn-in. NOTE 714 also COLLIDES with retail
    /// mission "Bastions II" — never blindly GetMission() this value as a mission id. Prefer
    /// <see cref="ResolveStarterTurnInObjectiveId"/> (data-driven) at call sites; this const is its fallback.
    /// </summary>
    public const int StarterTurnInObjectiveId = 714;

    /// <summary>
    /// R7 Stage 4 — the collision-guard key, DERIVED from mission data instead of a bare literal: the starter
    /// mission's seq-0 objective id (GetMission(<see cref="StarterMissionId"/>).Objectives[0].ObjectiveId = 714 on
    /// 707). Falls back to the shipped <see cref="StarterTurnInObjectiveId"/> const if the asset isn't resolvable.
    /// This data-drives the 714 turn-in guard so it adapts to the map's actual starter turn-in objective, while
    /// keeping the "never GetMission() the echoed id as a mission" contract — the lookup here is on the KNOWN
    /// starter mission (554), never on the echoed objective id.
    /// </summary>
    public static int ResolveStarterTurnInObjectiveId()
    {
        var mission = AssetManager.Instance.GetMission(StarterMissionId);
        if (mission?.Objectives != null
            && mission.Objectives.TryGetValue(0, out var objective)
            && objective.ObjectiveId > 0)
        {
            return objective.ObjectiveId;
        }

        return StarterTurnInObjectiveId;
    }

    /// <summary>The mission offered after the starter is turned in — 3032 "Live and Direct" (giver Rogers, 2477).</summary>
    public const int FollowUpMissionId = 3032;

    /// <summary>Authored follow-up chain: completed mission -> the follow-up it makes offerable (not in ReqMissionId data).</summary>
    public static readonly IReadOnlyDictionary<int, int> FollowUpChain = new Dictionary<int, int>
    {
        [StarterMissionId] = FollowUpMissionId,
    };

    /// <summary>Authored implicit prereqs: mission -> a prereq missing from its ReqMissionId data.</summary>
    public static readonly IReadOnlyDictionary<int, int> ImplicitPrereqs = new Dictionary<int, int>
    {
        [FollowUpMissionId] = StarterMissionId,
    };
}
