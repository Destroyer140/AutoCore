namespace AutoCore.Game.Managers.Asset;

using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;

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
        if (mapId == 707 && mapData.Templates.TryGetValue(17903, out var airlockStationaryObj)
            && airlockStationaryObj is TriggerTemplate airlockStationary)
        {
            // l1_rem_airlockstationary: original ActivateDelay = 18 (seconds). This is the real-time
            // dwell before the Red Tape airlock big-door auto-closes (see
            // TriggerManager.FireTriggerReactions). Live-tested 2026-07-06: the map data has NO
            // player-position/departure check gating the close (verified via NpcLevelScan
            // --findvarrefs 707 218 — var[218] "bigdooropened" has exactly one setter, this trigger's
            // timer, and one watcher, close-trigger 17933) and the open trigger (17901) is
            // ActivationCount=1 (one-shot forever, never re-arms), so a player who dawdles past 18s
            // gets permanently sealed in with no scripted way to reopen it. Bumped to 60s to give a
            // much more generous buffer while keeping the original "hurry up" pacing intent.
            airlockStationary.ActivateDelay = 60f;
        }
    }
}
