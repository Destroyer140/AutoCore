namespace AutoCore.Game.Structures;

using System.Linq;
using AutoCore.Game.Entities;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;

/// <summary>
/// Per-character runtime store for a map's logic variables (CVOGVariableManager equivalent).
///
/// The map defines variables (<see cref="MapData.Variables"/>) keyed by id; each has a Type that
/// determines how it is read (GhidraMCP-verified against the client's computed-variable evaluator
/// FUN_005afd40):
///   Type 0  = plain constant/flag — a mutable float (constants never change; flags are written by
///             VariableSet reactions). Seeded from InitialValue.
///   Type 7  = player vehicle (or on-foot character) health percent 0..1 — repair-pad / SCAB gates.
///   Type 9  = "has completed mission &lt;Value&gt;"   -> 1.0 / 0.0
///   Type 10 = "has completed objective &lt;Value&gt;" -> 1.0 / 0.0  (client FUN_0052c9d0: parent mission
///             completed, OR the mission is active and the player's active objective sequence is past it)
///   Type 11 = "has active mission &lt;Value&gt;"      -> 1.0 / 0.0  (e.g. var2 = mission 3032 active)
///   Type 12 = "has active objective &lt;Value&gt;"    -> 1.0 / 0.0
/// Other (computed) types fall back to the stored/initial value for now (extend as required).
///
/// Conditions compare two variables: var[LeftId] OP var[RightId] (both are ids). MapData.Variables is
/// shared/read-only across players, so mutable (Type 0) values live here per character.
/// </summary>
public class LogicVariableStore
{
    private const float True = 1.0f;
    private const float False = 0.0f;

    // Client-verified logic-variable types (CVOGVariable evaluator FUN_005afd40). Adopted from SCAR's
    // named-constant set; Type 10 (has-completed-objective, FUN_0052c9d0) is new to our tree.
    public const byte TypeConstant = 0;
    public const byte TypePlayerHealthPercent = 7;
    public const byte TypeHasCompletedMission = 9;
    public const byte TypeHasCompletedObjective = 10;
    public const byte TypeHasActiveMission = 11;
    public const byte TypeHasActiveObjective = 12;

    public SectorMap Map { get; }

    private readonly Character _character;
    private readonly Dictionary<int, float> _values = new();

    public LogicVariableStore(SectorMap map, Character character)
    {
        Map = map;
        _character = character;

        foreach (var kvp in map.MapData.Variables)
            _values[kvp.Key] = kvp.Value.InitialValue;
    }

    public float Get(int id)
    {
        if (!Map.MapData.Variables.TryGetValue(id, out var def))
            return False;

        switch (def.Type)
        {
            case TypeHasCompletedMission:
                return _character.CompletedMissionIds.Contains((int)def.Value) ? True : False;

            case TypeHasCompletedObjective:
                return HasCompletedObjective((int)def.Value) ? True : False;

            case TypeHasActiveMission:
                return _character.CurrentQuests.Any(q => q.MissionId == (int)def.Value) ? True : False;

            case TypeHasActiveObjective:
                return HasActiveObjective((int)def.Value) ? True : False;

            case TypePlayerHealthPercent:
                // The driver's vehicle HP/MaxHP as a 0..1 float (repair-pad / SCAB-field missions fire
                // CompleteObjective only when this == 1). See HealthPercent().
                return HealthPercent();

            case TypeConstant:
            default:
                return _values.TryGetValue(id, out var v) ? v : def.InitialValue;
        }
    }

    /// <summary>The driven vehicle's current HP as a fraction of max (0..1); falls back to the on-foot
    /// character when there is no vehicle (SCAR's target resolution — a repair-pad gate can fire while
    /// the activator is on foot). Returns 1.0 when there is no target or max HP is unknown/zero, so a
    /// "health == 100%" gate still passes for an undamaged/uninitialized player: retail client
    /// DoSpecialFetch @0x005afd40 case 7 defaults its accumulator to 1.0 when GetMaximumHP()==0.</summary>
    private float HealthPercent()
    {
        var target = (ClonedObjectBase)_character?.CurrentVehicle ?? _character;
        if (target == null)
            return True;

        var max = target.GetMaximumHP();
        if (max <= 0)
            return True;

        var pct = (float)target.GetCurrentHP() / max;
        return pct < 0f ? 0f : (pct > 1f ? 1f : pct);
    }

    public void Set(int id, float value)
    {
        _values[id] = value;
    }

    private bool HasActiveObjective(int objectiveId)
    {
        foreach (var quest in _character.CurrentQuests)
        {
            var mission = AssetManager.Instance.GetMission(quest.MissionId);
            if (mission != null
                && mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective)
                && objective.ObjectiveId == objectiveId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Client FUN_0052c9d0: an objective is "completed" if its parent mission is completed, or the
    /// mission is active and the player's active objective sequence is strictly past the target's sequence
    /// (advanced beyond it). Resolves the mission + target sequence from the asset DB.</summary>
    private bool HasCompletedObjective(int objectiveId)
    {
        var mission = AssetManager.Instance.GetMissionByObjectiveId(objectiveId);
        if (mission == null)
            return false;

        if (_character.CompletedMissionIds.Contains(mission.Id))
            return true;

        var targetSequence = -1;
        foreach (var objective in mission.Objectives.Values)
        {
            if (objective.ObjectiveId == objectiveId)
            {
                targetSequence = objective.Sequence;
                break;
            }
        }

        if (targetSequence < 0)
            return false;

        foreach (var quest in _character.CurrentQuests)
        {
            if (quest.MissionId == mission.Id && targetSequence < quest.ActiveObjectiveSequence)
                return true;
        }

        return false;
    }
}
