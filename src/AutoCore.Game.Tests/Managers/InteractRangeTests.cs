using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Managers;

using AutoCore.Game.Entities;
using AutoCore.Game.Managers;
using AutoCore.Game.Structures;

/// <summary>
/// R6 (final): the interact range is the honest 15.0 (the client's FindInteractionObject constant), and the server
/// measures it from the same forward CAR-POINT the client uses — vehicle center + forward * VehicleForwardMeasureOffset
/// — so the gate agrees with the "Press X to interact" prompt at every heading. Forward reuses the cone-fire
/// convention (rotated local +Z). See data/re_reports/dat_25f_usecases.md. The 25.0 constant (DAT_00aaa6fc) is NOT an
/// interact range (cursor select reach + dialog leash + patrol/culling reuse). These tests lock the range constant and
/// the forward-offset geometry; the offset MAGNITUDE is a live-tunable estimate.
/// </summary>
[TestClass]
public class InteractRangeTests
{
    [TestMethod]
    public void RangeConstant_IsTheClientInteractConstant()
    {
        Assert.AreEqual(NpcInteractHandler.ClientPressXInteractRange, NpcInteractHandler.MaxInteractDistance);
    }

    [TestMethod]
    public void InteractRange_IsShorterThanCursorSelectReach()
    {
        // Ghidra-verified + empirically observed: the interact constant (15) is shorter than the cursor select/pick
        // reach (25) — different concepts, not two interaction ranges.
        Assert.IsTrue(NpcInteractHandler.ClientPressXInteractRange < NpcInteractHandler.ClientCursorSelectReach);
    }

    [TestMethod]
    public void MeasurePoint_IsOffsetForwardAlongVehicleFacing()
    {
        var character = new Character();
        character.SetCoid(300001, true);
        var vehicle = new Vehicle();
        character.SetCurrentVehicleForTests(vehicle);
        vehicle.Position = new Vector3(100f, 5f, 200f);
        var off = NpcInteractHandler.VehicleForwardMeasureOffset;

        // Identity rotation -> local +Z forward -> measure point is +off in Z, unchanged X/Y.
        vehicle.Rotation = new Quaternion(0f, 0f, 0f, 1f);
        var mp = NpcInteractHandler.GetInteractMeasurePoint(character);
        Assert.AreEqual(100f, mp.X, 0.01f);
        Assert.AreEqual(5f, mp.Y, 0.01f);
        Assert.AreEqual(200f + off, mp.Z, 0.01f, "identity facing should offset +Z (forward, cone-fire convention)");

        // 180° yaw about Y (q = (0,1,0,0)) -> forward flips to -Z.
        vehicle.Rotation = new Quaternion(0f, 1f, 0f, 0f);
        mp = NpcInteractHandler.GetInteractMeasurePoint(character);
        Assert.AreEqual(200f - off, mp.Z, 0.01f, "180-degree yaw should flip the forward offset to -Z");

        // 90° yaw about Y (q = (0, sin45, 0, cos45)) -> forward points +X.
        var s = (float)System.Math.Sqrt(0.5);
        vehicle.Rotation = new Quaternion(0f, s, 0f, s);
        mp = NpcInteractHandler.GetInteractMeasurePoint(character);
        Assert.AreEqual(100f + off, mp.X, 0.02f, "90-degree yaw should offset +X");
        Assert.AreEqual(200f, mp.Z, 0.02f);
    }

    [TestMethod]
    public void MeasurePoint_FallsBackToPosition_WithoutVehicle()
    {
        var character = new Character();
        character.SetCoid(300002, true);
        // No vehicle set -> measure from the character position (no forward offset, no throw).
        var mp = NpcInteractHandler.GetInteractMeasurePoint(character);
        Assert.AreEqual(character.Position.X, mp.X, 0.01f);
        Assert.AreEqual(character.Position.Z, mp.Z, 0.01f);
    }
}
