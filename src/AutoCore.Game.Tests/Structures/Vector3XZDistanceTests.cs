using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Structures;

using AutoCore.Game.Structures;

/// <summary>
/// Covers the XZ-distance helpers that back the NPC combat-range checks (ramming fix). The bug was that
/// full-3D distance included Y, and NPC pursuit pins Y to the frozen spawn/last-waypoint height — so on
/// sloped terrain the Y gap inflated the distance past the weapon range and the standoff never latched,
/// driving the NPC into the target's center. The combat checks now compare on XZ only.
/// </summary>
[TestClass]
public class Vector3XZDistanceTests
{
    [TestMethod]
    public void DistXZ_IgnoresYSeparation()
    {
        var origin = new Vector3(0f, 0f, 0f);
        // 10 units away on the ground plane, but 200 units up (a steep frozen-Y gap).
        var target = new Vector3(6f, 200f, 8f);

        Assert.AreEqual(10f, origin.DistXZ(target), 1e-3f, "XZ distance must ignore the Y separation.");
        Assert.AreEqual(100f, origin.DistSqXZ(target), 1e-3f, "Squared XZ distance must ignore Y.");
    }

    [TestMethod]
    public void StandoffLatchesOnXZ_ButFullDistWouldNot()
    {
        // Scenario the fix targets: the NPC is essentially on top of the player in the ground plane
        // (well inside a MinStandoff of ~14) but a 200-unit frozen-Y gap makes the 3D distance huge.
        const float standoff = 14f;
        var npc = new Vector3(0f, 0f, 0f);
        var target = new Vector3(6f, 200f, 8f); // XZ dist 10, 3D dist ~200.2

        Assert.IsTrue(npc.DistXZ(target) <= standoff,
            "XZ basis: the NPC is within standoff and should STOP + fire, not keep closing.");
        Assert.IsTrue(npc.Dist(target) > standoff,
            "3D basis (old behavior): the Y gap defeats the standoff, so the NPC would ram the target.");
    }
}
