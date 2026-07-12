using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Mission;

using AutoCore.Game.Mission;

/// <summary>
/// R7 Stage 0: the tutorial mission ids were consolidated from duplicated consts (in NpcInteractHandler and
/// TNLConnection.Missions) into the single-source-of-truth TutorialMissionProfile. This stage is behavior-neutral,
/// so the profile MUST resolve to the exact map-707 values that were previously hardcoded. These tests lock that.
/// </summary>
[TestClass]
public class TutorialMissionProfileTests
{
    [TestMethod]
    public void Profile_HoldsTheMap707TutorialValues()
    {
        Assert.AreEqual(554, TutorialMissionProfile.StarterMissionId, "starter mission (New Day Dawning)");
        Assert.AreEqual(714, TutorialMissionProfile.StarterTurnInObjectiveId, "starter turn-in objective id");
        Assert.AreEqual(3032, TutorialMissionProfile.FollowUpMissionId, "follow-up (Live and Direct)");
    }

    [TestMethod]
    public void Profile_ChainMapsAreConsistent()
    {
        // Follow-up: completing 554 makes 3032 offerable; implicit prereq: 3032 needs 554 done first.
        Assert.AreEqual(TutorialMissionProfile.FollowUpMissionId, TutorialMissionProfile.FollowUpChain[TutorialMissionProfile.StarterMissionId]);
        Assert.AreEqual(TutorialMissionProfile.StarterMissionId, TutorialMissionProfile.ImplicitPrereqs[TutorialMissionProfile.FollowUpMissionId]);
        Assert.AreEqual(1, TutorialMissionProfile.FollowUpChain.Count);
        Assert.AreEqual(1, TutorialMissionProfile.ImplicitPrereqs.Count);
    }
}
