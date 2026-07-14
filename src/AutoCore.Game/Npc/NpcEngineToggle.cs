namespace AutoCore.Game.Npc;

/// <summary>
/// Master kill-switch for the adopted SCAR NPC-AI / ghosting / interest / pose engine (#14/#15).
/// Backed as a plain static bool so <see cref="AutoCore.Game.Diagnostics.WireIsolationLevers"/> can
/// bind it like every other lever (JSON key <c>EnableNpcAiEngine</c>, env <c>AUTOCORE_WIRE_NPC_AI_ENGINE</c>).
///
/// Default OFF: when false the server boots and plays byte-identical to comb-r2 — SectorServer.MainLoop
/// skips RebucketAllGrids/TickNpcs/ForcePathVehiclePoseDirty/pose-tick, GhostVehicle takes the legacy
/// comb-r2 pack path, and the interest scope query is bypassed.
/// </summary>
public static class NpcEngineToggle
{
    /// <summary>Process-global master enable for the adopted NPC-AI/ghost/pose engine. Default ON
    /// (comb-r4 production). Flip false as the bail switch to boot byte-identical to comb-r3.</summary>
    public static bool Enabled = true;
}
