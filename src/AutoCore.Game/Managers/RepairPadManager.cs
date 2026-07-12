namespace AutoCore.Game.Managers;

using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Utils;
using AutoCore.Utils.Memory;
using System.Collections.Generic;

/// <summary>
/// Repairs a player's vehicle while it sits on a repair pad / in a SCAB field (repair-pad clonebases
/// 2808/2816/2449 = Hestia/INC repair pads + quick-deploy stations). This is the mechanic behind mission 3050
/// "What's a SCAB Field?" (objId 5467 "Repair your vehicle at a SCAB field generator"): the pad regenerates HP
/// toward max, and the map's SCAB-field collision trigger completes the objective once health hits 100% —
/// which it evaluates via the type-7 "player health percent" var[64] (see LogicVariableStore). Ticked per
/// player from TNLConnection's per-write update, alongside CheckTriggersFor.
/// </summary>
public class RepairPadManager : Singleton<RepairPadManager>
{
    // Repair-pad / repair-station clonebase ids (obj_*_repair-pad / obj_*_repair-station). Same ids across maps.
    private static readonly HashSet<int> RepairPadCbids = new() { 2808, 2816, 2449 };

    private const float PadRadius = 9f;                 // parking tolerance around a pad
    private const float PadRadiusSq = PadRadius * PadRadius;

    // Per-continent cached pad positions (a map's pads are static map objects; positions never move).
    private readonly Dictionary<int, List<Vector3>> _padsByMap = new();

    public void Tick(Character character)
    {
        var vehicle = character?.CurrentVehicle;
        var map = character?.Map;
        if (vehicle == null || map == null)
            return;

        var max = vehicle.GetMaximumHP();
        if (max <= 0 || vehicle.GetCurrentHP() >= max)
            return; // no vehicle max, or already full — nothing to repair

        var pads = GetPads(map);
        if (pads.Count == 0)
            return;

        var pos = vehicle.Position;
        foreach (var pad in pads)
        {
            if (pos.DistSq(pad) <= PadRadiusSq)
            {
                // ~4% of max per tick so a damaged car tops off in a couple of seconds parked on the pad.
                var amount = System.Math.Max(1, max / 25);
                if (vehicle.ApplyRepairTick(amount))
                {
                    Logger.WriteLog(LogType.Debug,
                        "RepairPad: healing vehicle {0} +{1} -> {2}/{3} (on pad @map {4})",
                        vehicle.ObjectId.Coid, amount, vehicle.GetCurrentHP(), max, map.ContinentId);
                }
                return;
            }
        }
    }

    private List<Vector3> GetPads(SectorMap map)
    {
        if (_padsByMap.TryGetValue(map.ContinentId, out var cached))
            return cached;

        var pads = new List<Vector3>();
        foreach (var obj in map.Objects.Values)
        {
            if (RepairPadCbids.Contains(obj.CBID))
                pads.Add(obj.Position);
        }

        _padsByMap[map.ContinentId] = pads;
        Logger.WriteLog(LogType.Initialize, "RepairPad: cached {0} repair pad(s) on map {1}", pads.Count, map.ContinentId);
        return pads;
    }
}
