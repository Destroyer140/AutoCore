using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Managers;

using AutoCore.Game.Managers;

/// <summary>
/// R5: a client may only accept a mission from the NPC that actually gives it. The continent guard in
/// CanOfferMission already scopes offers/accepts by the character's continent (load-bearing — 21 giver CBIDs
/// are reused across continents); this npc-giver guard closes the remaining accept-path gap. Region-level
/// scoping is intentionally NOT attempted (region is not tracked at runtime; SectorMap RegionId = -1).
/// </summary>
[TestClass]
public class MissionNpcGuardTests
{
    [TestMethod]
    public void Grant_Refused_WhenNpcIsNotTheGiver()
    {
        // Mission given by Kelly (2468), but the player is talking to Gunny (12447): refuse.
        Assert.IsFalse(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: 2468, talkingToCbid: 12447));
    }

    [TestMethod]
    public void Grant_Allowed_WhenNpcIsTheGiver()
    {
        // Talking to the actual giver: allow.
        Assert.IsTrue(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: 2468, talkingToCbid: 2468));
    }

    [TestMethod]
    public void Grant_Allowed_ForNoGiverMission()
    {
        // Auto-granted / no-specific-giver missions (Mission.NPC <= 0, e.g. tutorial 554 New Day Dawning) are
        // never blocked by the giver check regardless of which NPC dialog echoed them.
        Assert.IsTrue(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: -1, talkingToCbid: 12447));
        Assert.IsTrue(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: 0, talkingToCbid: 12447));
    }

    [TestMethod]
    public void Grant_Allowed_WhenNpcUnresolved()
    {
        // NPC TFID did not resolve to a placed creature (talkingToCbid <= 0): fall back to the continent guard
        // alone rather than blocking a legitimate grant.
        Assert.IsTrue(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: 2468, talkingToCbid: 0));
        Assert.IsTrue(NpcInteractHandler.IsMissionGrantAllowedForNpc(missionGiverCbid: 2468, talkingToCbid: -1));
    }
}
