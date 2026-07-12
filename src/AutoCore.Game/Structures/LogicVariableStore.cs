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
///   Type 9  = "has completed mission &lt;Value&gt;"  -> 1.0 / 0.0
///   Type 11 = "has active mission &lt;Value&gt;"     -> 1.0 / 0.0  (e.g. var2 = mission 3032 active)
///   Type 12 = "has active objective &lt;Value&gt;"   -> 1.0 / 0.0
/// Other (computed) types fall back to the stored/initial value for now (not needed by the tutorial
/// gates; extend as required).
///
/// Conditions compare two variables: var[LeftId] OP var[RightId] (both are ids). MapData.Variables is
/// shared/read-only across players, so mutable (Type 0) values live here per character.
/// </summary>
public class LogicVariableStore
{
    private const float True = 1.0f;
    private const float False = 0.0f;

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
            case 9: // has completed mission <Value>
                return _character.CompletedMissionIds.Contains((int)def.Value) ? True : False;

            case 11: // has active mission <Value>
                return _character.CurrentQuests.Any(q => q.MissionId == (int)def.Value) ? True : False;

            case 12: // has active objective <Value>
                return HasActiveObjective((int)def.Value) ? True : False;

            case 7: // player health percent (e.g. var[64] 'l1_playerhealth_percent') — the driver's vehicle
                    // HP/MaxHP as a 0..1 float. Used by the SCAB-field / repair-pad missions ("repair your vehicle
                    // at a SCAB field"): the pad trigger fires CompleteObjective only when this == 1 (full health).
                    // Without it the var stayed at its init 0 and the objective could never complete.
                return HealthPercent();

            case 0: // constant / flag
            default:
                return _values.TryGetValue(id, out var v) ? v : def.InitialValue;
        }
    }

    /// <summary>The player's current vehicle HP as a fraction of max (0..1); 1.0 if there's no vehicle or max HP
    /// is unknown, so a "health == 100%" gate still passes for an undamaged/uninitialized player.</summary>
    private float HealthPercent()
    {
        var veh = _character?.CurrentVehicle;
        if (veh == null)
            return True;

        var max = veh.GetMaximumHP();
        if (max <= 0)
            return True;

        var pct = (float)veh.GetCurrentHP() / max;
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
}
