namespace AutoCore.Game.Managers;

using System.Linq;
using System.Text.RegularExpressions;
using AutoCore.Database.World.Models;
using AutoCore.Game.CloneBases;
using AutoCore.Game.Constants;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers.Asset;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Utils;
using AutoCore.Utils.Memory;

public class AssetManager : Singleton<AssetManager>
{
    private bool DataLoaded { get; set; }
    private WADLoader WADLoader { get; } = new();
    private GLMLoader GLMLoader { get; } = new();
    private MapDataLoader MapDataLoader { get; } = new();
    private WorldDBLoader WorldDBLoader { get; } = new();

    public string GamePath { get; private set; }
    public ServerType ServerType { get; private set; }
    public bool AllowMissingCBID { get; set; } = false;

    #region Initialize
    public bool Initialize(string gamePath, ServerType serverType, bool allowMissingCBID = false)
    {
        Logger.WriteLog(LogType.Initialize, $"Initializing Asset Manager for {serverType}...");

        GamePath = gamePath;
        ServerType = serverType;
        AllowMissingCBID = allowMissingCBID;

        if (!Directory.Exists(GamePath) || !File.Exists(Path.Combine(GamePath, "exe", "autoassault.exe")))
        {
            Logger.WriteLog(LogType.Error, "Invalid GamePath is set in the config!");
            return false;
        }

        return true;
    }

    public bool LoadAllData()
    {
        if (DataLoaded)
            return false;

        var loadWadTask = Task<bool>.Factory.StartNew(() =>
        {
            try
            {
                var wadPath = Path.Combine(GamePath, "clonebase.wad");
                Logger.WriteLog(LogType.Initialize, $"Loading WAD file from: {wadPath}");
                
                if (!File.Exists(wadPath))
                {
                    Logger.WriteLog(LogType.Error, $"WAD file not found at: {wadPath}");
                    return false;
                }
                
                var result = WADLoader.Load(wadPath);
                if (result)
                {
                    Logger.WriteLog(LogType.Initialize, $"WAD loaded successfully. Total CloneBases: {WADLoader.CloneBases.Count}");
                    var characterCount = WADLoader.CloneBases.Values.Count(cb => cb is CloneBaseCharacter);
                    Logger.WriteLog(LogType.Initialize, $"Character CloneBases found: {characterCount}");
                }
                else
                {
                    Logger.WriteLog(LogType.Error, "WAD file failed to load");
                }
                
                return result;
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"Exception while loading WAD: {ex}");
                Logger.WriteLog(LogType.Error, $"Stack trace: {ex.StackTrace}");
                return false;
            }
        });

        var loadGLMTask = Task<bool>.Factory.StartNew(() =>
        {
            try
            {
                return GLMLoader.Load(GamePath);
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"Exception while loading GLM: {ex}");
                return false;
            }
        });

        var loadWorldDBTask = loadGLMTask.ContinueWith((prevTask) =>
        {
            try
            {
                if (!prevTask.Result)
                    return false;

                return WorldDBLoader.Load();
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"Exception while loading WorldDB: {ex}");
                return false;
            }
        });

        var loadMapDataTask = Task.WhenAll(loadGLMTask, loadWorldDBTask).ContinueWith((previousValues) =>
        {
            try
            {
                if (previousValues.Result.Any(r => !r))
                    return false;

                return MapDataLoader.Load();
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"Exception while loading MapData: {ex}");
                return false;
            }
        });

        Task.WaitAll(loadWadTask, loadGLMTask, loadWorldDBTask, loadMapDataTask);

        var successes = new List<string>();
        var failures = new List<string>();
        
        if (loadWadTask.Result)
            successes.Add("WAD");
        else
            failures.Add("WAD");
            
        if (loadGLMTask.Result)
            successes.Add("GLM");
        else
            failures.Add("GLM");
            
        if (loadWorldDBTask.Result)
            successes.Add("WorldDB");
        else
            failures.Add("WorldDB");
            
        if (loadMapDataTask.Result)
            successes.Add("MapData");
        else
            failures.Add("MapData");

        // Continue if at least WAD or GLM loaded successfully (these are critical)
        var hasCriticalAssets = loadWadTask.Result || loadGLMTask.Result;
        
        if (successes.Count > 0)
        {
            Logger.WriteLog(LogType.Initialize, $"Successfully loaded asset components: {string.Join(", ", successes)}");
        }
        
        if (failures.Count > 0)
        {
            Logger.WriteLog(LogType.Error, $"Failed to load asset components: {string.Join(", ", failures)}. Continuing with available assets.");
        }

        if (!hasCriticalAssets)
        {
            Logger.WriteLog(LogType.Error, "No critical assets (WAD or GLM) were loaded successfully. Cannot continue.");
            return false;
        }

        DataLoaded = true;

        if (failures.Count == 0)
        {
            Logger.WriteLog(LogType.Initialize, "Asset Manager has loaded all data!");
        }
        else
        {
            Logger.WriteLog(LogType.Initialize, $"Asset Manager loaded partial data ({successes.Count}/{successes.Count + failures.Count} components).");
        }

        BuildCrumbleMeshIndex();

        return true;
    }
    #endregion

    #region Crumble mesh (physics.glm "has debris" signal)

    // Base PhysicsName -> true if physics.glm contains numbered broken-piece companion meshes
    // (e.g. "..._Stalagmite01_pt01.cache" / "..._bunker_part01.cache"). Verified 2026-07-05/06 RE:
    // this is the client's actual crumble/debris capability, independent of Mass (some Mass==0 static-look
    // structures - military bunker, human housing variants - genuinely have crumble pieces authored, while
    // others - plain Housing, Warehouse, Factory - do not). See [[breakable-object-flags]].
    private static readonly Regex CrumblePieceRegex = new(@"^(?<baseName>.+?)_(?:pt|part)\d+\.(?:cache|tk)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private HashSet<string> _crumbleCapablePhysicsNames;

    private void BuildCrumbleMeshIndex()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileName in GLMLoader.GetAllFileNames())
        {
            var match = CrumblePieceRegex.Match(fileName);
            if (match.Success)
                set.Add(match.Groups["baseName"].Value);
        }

        _crumbleCapablePhysicsNames = set;
        Logger.WriteLog(LogType.Initialize, $"AssetManager: Indexed {set.Count} crumble-capable physics names from GLM archives");
    }

    /// <summary>True if this clonebase PhysicsName has authored broken-piece debris meshes in physics.glm.</summary>
    public bool HasCrumbleMesh(string physicsName)
    {
        if (string.IsNullOrEmpty(physicsName) || _crumbleCapablePhysicsNames == null)
            return false;

        return _crumbleCapablePhysicsNames.Contains(physicsName);
    }

    #endregion

    #region WAD
    public Mission.Mission GetMission(int missionId)
    {
        if (WADLoader.Missions.TryGetValue(missionId, out var mission))
            return mission;
        return null;
    }

    public IEnumerable<Mission.Mission> GetAllMissions()
    {
        return WADLoader.Missions.Values;
    }

    public Mission.Mission GetMissionByObjectiveId(int objectiveId)
    {
        foreach (var mission in WADLoader.Missions.Values)
        {
            foreach (var objective in mission.Objectives.Values)
            {
                if (objective.ObjectiveId == objectiveId)
                    return mission;
            }
        }
        return null;
    }

    public Mission.MissionObjective GetObjectiveById(int objectiveId)
    {
        foreach (var mission in WADLoader.Missions.Values)
        {
            foreach (var objective in mission.Objectives.Values)
            {
                if (objective.ObjectiveId == objectiveId)
                    return objective;
            }
        }
        return null;
    }

    public IEnumerable<Mission.Mission> GetMissionsForContinent(int continentId)
    {
        return WADLoader.Missions.Values.Where(m => m.Continent == continentId);
    }

    public IEnumerable<Mission.Mission> GetAutoAssignMissions()
    {
        return WADLoader.Missions.Values.Where(m => m.AutoAssign != 0);
    }

    public CloneBase GetCloneBase(int CBID)
    {
        if (WADLoader.CloneBases.TryGetValue(CBID, out CloneBase value))
            return value;

        return null;
    }

    public T GetCloneBase<T>(int CBID) where T : CloneBase
    {
        return GetCloneBase(CBID) as T;
    }

    public List<int> GetAllCharacterCBIDs()
    {
        var characterCBIDs = new List<int>();
        Logger.WriteLog(LogType.Debug, $"GetAllCharacterCBIDs: Total CloneBases loaded: {WADLoader.CloneBases.Count}");

        foreach (var kvp in WADLoader.CloneBases)
        {
            var cloneBaseType = kvp.Value.GetType().Name;
            if (kvp.Value is CloneBaseCharacter)
            {
                characterCBIDs.Add(kvp.Key);
                Logger.WriteLog(LogType.Debug, $"GetAllCharacterCBIDs: Found character CBID {kvp.Key} (Type: {cloneBaseType})");
            }
        }

        Logger.WriteLog(LogType.Debug, $"GetAllCharacterCBIDs: Found {characterCBIDs.Count} character CBIDs out of {WADLoader.CloneBases.Count} total CloneBases");
        return characterCBIDs.OrderBy(x => x).ToList();
    }

    /// <summary>
    /// Returns all loaded CloneBases as a dictionary.
    /// </summary>
    public IReadOnlyDictionary<int, CloneBase> GetAllCloneBases()
    {
        return WADLoader.CloneBases;
    }

    public IReadOnlyDictionary<int, Structures.Skill> GetAllSkills()
    {
        return WADLoader.Skills;
    }
    #endregion

    #region GLM
    public BinaryReader GetFileReaderFromGLMs(string fileName) => GLMLoader.GetReader(fileName);
    public MemoryStream GetFileStreamFromGLMs(string fileName) => GLMLoader.GetStream(fileName);
    public bool HasFileInGLMs(string fileName) => GLMLoader.CanGetReader(fileName);
    #endregion

    #region WorldDB

    public ContinentObject GetContinentObject(int continentObjectId)
    {
        if (WorldDBLoader.ContinentObjects == null)
            return null;

        if (WorldDBLoader.ContinentObjects.TryGetValue(continentObjectId, out var result))
            return result;

        return null;
    }

    public IEnumerable<ContinentObject> GetContinentObjects()
    {
        if (WorldDBLoader.ContinentObjects == null)
            return Enumerable.Empty<ContinentObject>();

        return WorldDBLoader.ContinentObjects.Values;
    }

    /// <summary>
    /// Looks up a continent object directly from wad.xml, bypassing the filter.
    /// Used for error messages when a map transfer fails because the map file is missing.
    /// </summary>
    public ContinentObject GetContinentObjectFromWad(int continentObjectId)
    {
        try
        {
            var wadXmlPath = Path.Combine(GamePath, "wad.xml");
            if (!File.Exists(wadXmlPath))
                return null;

            var allContinents = WadXmlWorldDataLoader.LoadContinentObjects(wadXmlPath);
            if (allContinents.TryGetValue(continentObjectId, out var result))
                return result;
        }
        catch
        {
            // Ignore errors - this is just for diagnostics
        }
        return null;
    }

    // --- Creature enhancements (tCreatureEnhancement) --------------------------------------------------
    // Lazy-loaded once from wad.xml and cached; multimap keyed by sinLevelAdjust (the tier a spawn's SIGNED
    // LevelOffset selects). See WadXmlWorldDataLoader.LoadCreatureEnhancements + SpawnPoint.SpawnCreature.
    private IDictionary<int, List<CreatureEnhancement>> _creatureEnhancements;

    private IDictionary<int, List<CreatureEnhancement>> CreatureEnhancements
    {
        get
        {
            if (_creatureEnhancements == null)
            {
                try
                {
                    var wadXmlPath = Path.Combine(GamePath, "wad.xml");
                    _creatureEnhancements = File.Exists(wadXmlPath)
                        ? WadXmlWorldDataLoader.LoadCreatureEnhancements(wadXmlPath)
                        : new Dictionary<int, List<CreatureEnhancement>>();
                }
                catch
                {
                    _creatureEnhancements = new Dictionary<int, List<CreatureEnhancement>>();
                }
            }
            return _creatureEnhancements;
        }
    }

    // --- Vehicle templates (tVehicleTemplate) -----------------------------------------------------------
    // Lazy-loaded once from wad.xml + cached. A "template vehicle" is an AI car built from a chassis + driver +
    // weapon/armor clonebases at spawn time, keyed by its template index (NOT a clonebase id). See
    // VehicleTemplate + SpawnPoint template-vehicle spawning (Gunny's Final-Exam car #580).
    private IDictionary<int, VehicleTemplate> _vehicleTemplates;

    private IDictionary<int, VehicleTemplate> VehicleTemplates
    {
        get
        {
            if (_vehicleTemplates == null)
            {
                try
                {
                    var wadXmlPath = Path.Combine(GamePath, "wad.xml");
                    _vehicleTemplates = File.Exists(wadXmlPath)
                        ? WadXmlWorldDataLoader.LoadVehicleTemplates(wadXmlPath)
                        : new Dictionary<int, VehicleTemplate>();
                }
                catch
                {
                    _vehicleTemplates = new Dictionary<int, VehicleTemplate>();
                }
            }
            return _vehicleTemplates;
        }
    }

    /// <summary>Look up a tVehicleTemplate row by template index (e.g. 580 = Gunny's Final-Exam car), or null.</summary>
    public VehicleTemplate GetVehicleTemplate(int templateId)
        => VehicleTemplates.TryGetValue(templateId, out var t) ? t : null;

    // tCreatureAI profiles (NPC-AI behavior tuning: CreatureSpecific.AIBehavior/AIID -> AICode + val1..20).
    // Lazily loaded from wad.xml the same way VehicleTemplates is; consumed only by SpawnPoint.BuildNpcAi
    // (engine-on). An empty table is harmless — BuildNpcAi still hands out a basic NpcAiState (NPC.md §10).
    private IDictionary<int, CreatureAiProfile> _creatureAiProfiles;

    private IDictionary<int, CreatureAiProfile> CreatureAiProfiles
    {
        get
        {
            if (_creatureAiProfiles == null)
            {
                try
                {
                    var wadXmlPath = Path.Combine(GamePath, "wad.xml");
                    _creatureAiProfiles = File.Exists(wadXmlPath)
                        ? WadXmlWorldDataLoader.LoadCreatureAiProfiles(wadXmlPath)
                        : new Dictionary<int, CreatureAiProfile>();
                }
                catch
                {
                    _creatureAiProfiles = new Dictionary<int, CreatureAiProfile>();
                }
            }
            return _creatureAiProfiles;
        }
    }

    /// <summary>Look up a tCreatureAI profile by AIID (a creature's <c>CreatureSpecific.AIBehavior</c>), or null
    /// if that id is unauthored. A null result is safe: <see cref="Entities.SpawnPoint"/> still builds a basic AI.</summary>
    public CreatureAiProfile GetCreatureAiProfile(int aiId)
        => CreatureAiProfiles.TryGetValue(aiId, out var p) ? p : null;

    /// <summary>Pick a random creature enhancement for the given SIGNED tier (the sinLevelAdjust key a spawn's
    /// LevelOffset selects), or null if that tier has no authored enhancement. Mirrors SelectRandomEnhancement
    /// @0x5685e0 — a uniform pick among the enhancements sharing that tier.</summary>
    public CreatureEnhancement SelectRandomEnhancement(int tier, System.Random rng)
    {
        if (CreatureEnhancements.TryGetValue(tier, out var list) && list.Count > 0)
            return list[rng.Next(list.Count)];
        return null;
    }

    public MapData GetMapData(int mapId)
    {
        if (MapDataLoader.MapDatas.TryGetValue(mapId, out var result))
            return result;

        return null;
    }

    public ConfigNewCharacter GetConfigNewCharacterFor(byte characterRace, byte characterClass)
    {
        if (ServerType != ServerType.Global && ServerType != ServerType.Both)
            throw new Exception("Invalid server type!");

        if (WorldDBLoader.ConfigNewCharacters == null)
            return null;

        if (WorldDBLoader.ConfigNewCharacters.TryGetValue(Tuple.Create(characterRace, characterClass), out var result))
            return result;

        return null;
    }

    public ConfigNewCharacter GetConfigNewCharacterFallback(byte characterRace, byte characterClass)
    {
        if (ServerType != ServerType.Global && ServerType != ServerType.Both)
            throw new Exception("Invalid server type!");

        if (WorldDBLoader.ConfigNewCharacters == null)
            return null;

        // First try: same race, any class
        var sameRaceConfig = WorldDBLoader.ConfigNewCharacters
            .FirstOrDefault(kvp => kvp.Key.Item1 == characterRace)
            .Value;
        if (sameRaceConfig != null)
            return sameRaceConfig;

        // Second try: any race, same class
        var sameClassConfig = WorldDBLoader.ConfigNewCharacters
            .FirstOrDefault(kvp => kvp.Key.Item2 == characterClass)
            .Value;
        if (sameClassConfig != null)
            return sameClassConfig;

        // Third try: any available config
        return WorldDBLoader.ConfigNewCharacters.Values.FirstOrDefault();
    }

    public List<string> GetAllAvailableConfigs()
    {
        if (WorldDBLoader.ConfigNewCharacters == null)
            return new List<string>();

        return WorldDBLoader.ConfigNewCharacters
            .Select(kvp => $"Race {kvp.Key.Item1}, Class {kvp.Key.Item2}")
            .OrderBy(x => x)
            .ToList();
    }

    public ConfigNewCharacter GenerateConfigFromGameData(byte characterRace, byte characterClass)
    {
        if (WADLoader.CloneBases == null || WADLoader.CloneBases.Count == 0)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No CloneBases loaded");
            return null;
        }

        // Find first available vehicle
        var vehicle = WADLoader.CloneBases.Values
            .FirstOrDefault(cb => cb.Type == CloneBaseObjectType.Vehicle);
        if (vehicle == null)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No vehicles found in game data");
            return null;
        }

        // Find first available powerplant
        var powerPlant = WADLoader.CloneBases.Values
            .FirstOrDefault(cb => cb.Type == CloneBaseObjectType.PowerPlant);
        if (powerPlant == null)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No powerplants found in game data");
            return null;
        }

        // Find first available armor
        var armor = WADLoader.CloneBases.Values
            .FirstOrDefault(cb => cb.Type == CloneBaseObjectType.Armor);
        if (armor == null)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No armor found in game data");
            return null;
        }

        // Find first available weapon
        var weapon = WADLoader.CloneBases.Values
            .FirstOrDefault(cb => cb.Type == CloneBaseObjectType.Weapon);
        if (weapon == null)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No weapons found in game data");
            return null;
        }

        // `wad.xml` uses CBIDRaceItem that points to a CloneBase with `intType=6` (Item).
        // AutoCore previously looked for CloneBaseObjectType.RaceItem (70), but those clonebases don't exist in `clonebase.wad`.
        // So, for a last-resort generated config, just pick the first Item.
        var raceItem = WADLoader.CloneBases.Values
            .FirstOrDefault(cb => cb.Type == CloneBaseObjectType.Item);
        if (raceItem == null)
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No items found in game data (needed for RaceItem slot)");
            return null;
        }

        // Find first available map/town
        var startTown = -1;
        if (MapDataLoader.MapDatas != null && MapDataLoader.MapDatas.Count > 0)
        {
            startTown = MapDataLoader.MapDatas.Keys.First();
        }
        else
        {
            Logger.WriteLog(LogType.Error, "GenerateConfigFromGameData: No maps found in game data");
            return null;
        }

        var config = new ConfigNewCharacter
        {
            Race = characterRace,
            Class = characterClass,
            OptionCode = 0,
            PowerPlant = powerPlant.CloneBaseSpecific.CloneBaseId,
            Armor = armor.CloneBaseSpecific.CloneBaseId,
            RaceItem = raceItem.CloneBaseSpecific.CloneBaseId,
            SkillBattleMode1 = 0,
            SkillBattleMode2 = 0,
            SkillBattleMode3 = 0,
            StartSkill = 0,
            StartTown = startTown,
            Trailer = 0,
            Vehicle = vehicle.CloneBaseSpecific.CloneBaseId,
            Weapon = weapon.CloneBaseSpecific.CloneBaseId
        };

        Logger.WriteLog(LogType.Network, $"GenerateConfigFromGameData: Generated config for Race {characterRace}, Class {characterClass} - Vehicle: {config.Vehicle}, PowerPlant: {config.PowerPlant}, Armor: {config.Armor}, Weapon: {config.Weapon}, StartTown: {config.StartTown}");

        return config;
    }

    public LootTable GetLootTable(int lootTableId)
    {
        if (WorldDBLoader.LootTables == null)
            return null;

        if (WorldDBLoader.LootTables.TryGetValue(lootTableId, out var result))
            return result;

        return null;
    }

    public IEnumerable<LootTable> GetAllLootTables()
    {
        if (WorldDBLoader.LootTables == null)
            return Enumerable.Empty<LootTable>();

        return WorldDBLoader.LootTables.Values;
    }

    /// <summary>
    /// The authentic destruction drop table (wad.xml tLootWeights: CBIDDestroyed -> [CBIDLoot, weight]).
    /// Returns an empty list if the destroyed CBID has no defined drops.
    /// </summary>
    public IReadOnlyList<LootWeightEntry> GetLootWeights(int cbidDestroyed)
    {
        if (WorldDBLoader.LootWeights != null && WorldDBLoader.LootWeights.TryGetValue(cbidDestroyed, out var result))
            return result;

        return Array.Empty<LootWeightEntry>();
    }
    #endregion
}
