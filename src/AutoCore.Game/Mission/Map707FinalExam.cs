namespace AutoCore.Game.Mission;

/// <summary>
/// Single source of truth + feature flag for the map-707 Final Exam (mission 3037) template-vehicle car spawn
/// ("Defeat Gunny Sioux", objId 5422 kills template vehicle #580). Full RE:
/// data/re_reports/template_vehicle_580_car_spawn_design.md.
///
/// The reaction graph is intact and reaches the car spawn point cleanly; the only gaps are server-side (no
/// template-vehicle instantiation, Activate-of-a-SpawnPoint being a no-op, the GhostVehicle null-DBData crash).
/// This wiring is gated behind <see cref="Enabled"/> (default FALSE) per the v265 default-off precedent: the
/// spawn subsystem is crash-prone new territory (server-side vehicle construction + ghost streaming), so the
/// shipped build stays inert until the flag is flipped for a live test.
/// </summary>
internal static class Map707FinalExam
{
    /// <summary>Master switch for the template-vehicle spawn subsystem. DEFAULT ON (user 2026-07-12: it spawned
    /// cleanly once, so run it by default; a crash/AV dump is useful diagnostic info). /finalexamcar off disables.</summary>
    public static bool Enabled = true;

    public const int MapId = 707;

    /// <summary>The Final-Exam car template index (tVehicleTemplate #580 = "Armsman 'Gunny' Sioux", chassis 12425).</summary>
    public const int GunnyCarTemplateId = 580;
}
