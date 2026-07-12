namespace AutoCore.Game.Mission;

using System.Collections.Generic;

/// <summary>
/// Single source of truth for the map-707 (Ark Bay) tutorial AIRLOCK script override. Full RE:
/// data/re_reports/airlock_two_system_re.md + the 2026-07-12 four-front workflow map.
///
/// PROBLEM (player-reported, live): the airlock is a 5-stage collision corridor (x644 outer door → x706/x756
/// FX volumes → x783 init-sequence → x810 big-gate). The two FUNCTIONAL invisible physics barriers are deleted
/// only at the END of deep native cascades (outer wall 16458 @x663 via reaction 16498 ~10s after door-1; main
/// wall 16339 @x887 via reaction 16340 behind two chained 2s delays), while the VISIBLE gate is a SEPARATE
/// collision (17901) with no barrier tie. A fast drive clips the visual gate open but tunnels past the
/// barrier-delete collisions → "invisible wall in an open doorway" soft-lock. The auto re-close (18s timer
/// 17903 → 17933 → 16343) and the far-side re-seal collision (16341 → Create 16339/16458) then compound it,
/// re-trapping the player on backtrack ("locked to locked").
///
/// FIX (server-side, no game-file edits): AutoCore has no server-side physics, so a barrier is enforced
/// client-side and the server's Delete/Create reaction FORWARD (0x206C) is what makes the client drop/restore
/// its own wall. So the whole failure is TIMING. We:
///   1. On airlock entry, deterministically forward the two barrier Deletes on a short fixed clock (keyed per
///      player), so both walls drop before any drive speed can reach them. Native FX cascade still plays as the
///      player drives (kept scenic/faithful — lightning fires where the player actually is, not on a blind clock).
///   2. Suppress the auto re-close timer (17903) → collapses the whole close chain; the door never auto-shuts.
///   3. Strip the far-side closer's (16341) barrier RE-CREATE reactions (keep its forward-progression ones).
///   4. Re-seal + close the door only on Guns-of-the-Expansion (3036) TURN-IN, when the player is safely at
///      Gunny and a re-created wall can never trap them.
/// HandleDelete is idempotent (null-safe) and HandleCreate is forward-only, so re-firing is crash-safe.
/// </summary>
internal static class Map707Airlock
{
    public const int MapId = 707;

    /// <summary>Guns of the Expansion — turning this in (meeting Gunny Sioux, obj 5461) fires the seal.</summary>
    public const int GunsOfExpansionMissionId = 3036;

    /// <summary>
    /// The FX collision volumes the player drives through (+x order: 15813 outer door @x644, 16377 @x706,
    /// 16407 @x756, 15815 init-sequence @x783). First one hit schedules the barrier clear (once per player).
    /// </summary>
    public static readonly IReadOnlyCollection<long> EntryTriggerCoids =
        new HashSet<long> { 15813, 16377, 16407, 15815 };

    /// <summary>
    /// The two barrier-Delete reactions to forward deterministically on entry: 16498 = outer entry wall
    /// (object 16458 @x663), 16340 = main door-3 wall (object 16339 @x887, the load-bearing one).
    /// </summary>
    public static readonly List<long> BarrierClearReactions = new() { 16498, 16340 };

    /// <summary>18s big-door auto-close timer. Suppressing it collapses 17903 → var218 → 17933 → 16343.</summary>
    public const long AutoCloseTimerCoid = 17903;

    /// <summary>Far-side closer collision (@x966); keep its progression reactions, strip only the re-seal Creates.</summary>
    public const long CloserTriggerCoid = 16341;

    /// <summary>Barrier RE-CREATE reactions to remove from 16341 (17299 = main wall 16339, 16345 = outer wall 16458).</summary>
    public static readonly IReadOnlyList<long> CloserReSealReactions = new long[] { 17299, 16345 };

    /// <summary>
    /// Fired on Guns-of-the-Expansion turn-in (player at Gunny): close the big door (17929 Delete opening-mesh
    /// 17925, 17926 Create closed-mesh 8915) and restore both physics barriers (17299 Create 16339, 16345
    /// Create 16458). Order: close visual first, then re-seal.
    /// </summary>
    public static readonly List<long> SealReactions = new() { 17929, 17926, 17299, 16345 };
}
