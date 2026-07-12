namespace AutoCore.Game.Managers.Asset;

using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Mission;

public class MapDataLoader
{
    public Dictionary<int, MapData> MapDatas { get; } = new();

    public bool Load()
    {
        foreach (var continentObject in AssetManager.Instance.GetContinentObjects())
        {
            var reader = AssetManager.Instance.GetFileReaderFromGLMs($"{continentObject.MapFileName}.fam");
            if (reader == null)
                continue;

            var mapData = new MapData(continentObject);
            mapData.Read(reader);
            ApplyKnownMapDataOverrides(continentObject.Id, mapData);

            MapDatas.Add(continentObject.Id, mapData);
        }

        return true;
    }

    /// <summary>
    /// Hand-picked, deliberate deviations from the shipped map data, applied after parsing. Each entry
    /// must document the ORIGINAL value and the reason for overriding it — these are live-server fixes
    /// for problems the original data doesn't guard against, not corrections to bad parsing.
    /// </summary>
    private static void ApplyKnownMapDataOverrides(int mapId, MapData mapData)
    {
        // (No active overrides.) v214 formerly bumped map-707 trigger 17903 (the airlock big-door VISUAL-close
        // timer) ActivateDelay 18->60s to prevent a supposed "dawdle-softlock" (player idles inside, door auto-closes,
        // sealed in). A 2026-07-12 two-system re-RE (data/re_reports/airlock_two_system_re.md) DISPROVED that premise:
        // the airlock's real passability gate is a SEPARATE invisible collision barrier (coid 16339
        // invis_physics_10x05rect) — removed ~2s after approach (trigger 15825 -> reaction 16340) and re-sealed ONLY
        // when the player crosses to the Gunny side (collision trigger 16341 -> reaction 17299). Trigger 17903 drives
        // ONLY the 3-mesh COSMETIC door (8915/16441/17925 via var[218]); it never blocks movement. So a dawdling
        // player can drive straight through the visually-"closed" door because the barrier is already gone — the
        // softlock never existed. The 60s bump only WIDENED the barrier-vs-visual desync (barrier seals on crossing,
        // but the door LOOKED open until +60s = "invisible wall in an open doorway"). Reverted to the shipped 18s by
        // removing the override. Value-only revert: v212/v213 still honor ActivateDelay deferral, so the door still
        // animates shut over 18s (not instantly). Keep this method as the extension point for future real overrides.

        // Map-707 airlock: stop the far-side closer (16341, @x966) from RE-SEALING the invisible physics
        // barrier the moment the player crosses — that mid-corridor collision re-seal is what re-trapped a
        // fast/backtracking player ("locked to locked"). Remove ONLY its barrier RE-CREATE reactions
        // (17299 main wall, 16345 outer wall); KEEP its forward-progression reactions (17911 delete cavern
        // walls, 17921 repairbind_outside). The re-seal + door-close now fire on Guns-of-the-Expansion (3036)
        // turn-in instead (NpcInteractHandler.SendMissionCompletion), when the player is safely at Gunny.
        if (mapId == Map707Airlock.MapId
            && mapData.Templates.TryGetValue(Map707Airlock.CloserTriggerCoid, out var closerTemplate)
            && closerTemplate is TriggerTemplate closer)
        {
            var removed = closer.Reactions.RemoveAll(r => Map707Airlock.CloserReSealReactions.Contains(r));
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Initialize,
                "Map707 airlock override: stripped {0} re-seal reaction(s) from closer {1} (kept progression); reseal deferred to 3036 turn-in.",
                removed, Map707Airlock.CloserTriggerCoid);
        }
    }
}
