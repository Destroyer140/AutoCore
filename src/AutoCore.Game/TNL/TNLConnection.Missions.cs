namespace AutoCore.Game.TNL;

using System.IO;
using System.Text;
using AutoCore.Game.Constants;
using AutoCore.Game.Managers;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Packets;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Utils;

public partial class TNLConnection
{
    private const int MissionSyncInitialDelayMs = 1500;
    private const int MissionSyncMinDelayMs = 200;
    private const int MissionSyncFallbackMs = 12000;
    private const int TutorialGrantAfterStage3Ms = 250;
    private const int SectorHashCoidsPerTick = 8;
    private const int MissionObjectiveStateDelayMs = 1500;
    private const int TutorialMissionId = 554;
    private const int TutorialTurnInObjectiveId = 714;
    private const long TutorialGiveMissionReaction = 14137L;
    private const long TutorialSetActiveObjectiveReaction = 17935L;
    private const int TutorialFollowUpMissionId = 3032;
    private const long TutorialGateTriggerCoid = 17916L;
    private static readonly long[] TutorialGateOpenReactions = [17914L, 17915L, 17913L];
    private const string MissionSyncBuildTag = BuildInfo.MissionSyncBuildTag;
    private bool _sectorHashPrimed;
    private IReadOnlyList<long> _sectorHashPrimeQueue;
    private int _sectorHashPrimeIndex;
    private bool _sectorHashPrimeComplete;
    private long _tutorialGrantDueMs;
    private const int MissionFinishDelayMs = 100;
    private const int GiveMissionActivatorVariants = 3;
    private const int GateProximityLogIntervalMs = 3000;
    private static readonly long[] TutorialGateWallObjectCoids = [17337L, 17324L, 17325L, 17336L];

    private bool _soloConvoyInfoSent;

    private bool _missionsSynced;
    private bool _tutorialReplayDone;
    internal bool IsTutorialMissionReplayDone => _tutorialReplayDone;
    private bool _objectiveStateSent;
    private bool _pendingObjectiveState;
    private long _sectorReadyAtMs;
    private Character _missionSyncCharacter;
    private long _missionSyncInitialDueMs;
    private long _missionSyncFallbackDueMs;
    private long _objectiveStateDueMs;
    private bool _missionSyncInitialFired;
    private bool _missionSyncFallbackFired;

    private long _pendingFollowUpDialogDueMs;
    private TFID _pendingFollowUpNpcTfid;
    private List<int> _pendingFollowUpMissionIds;
    private const int FollowUpDialogDelayMs = 0;
    private const int TurnInDialogDelayMs = 1500;

    private long _pendingTurnInDialogDueMs;
    private TFID _pendingTurnInNpcTfid;
    private List<int> _pendingTurnInMissionIds;
    private bool _tutorialTurnInDialogPrimed;

    private long _pendingMissionFinishDueMs;
    private int _pendingMissionFinishId;
    private int _pendingMissionFinishObjectiveId;
    private bool _tutorialGateFiredInZone;
    private bool _tutorialGateOpened;
    private long _lastGateProximityLogMs;
    private bool _gateDiagDumpDone;

    // Collision triggers are now driven by the generic trigger/condition/variable system on all maps
    // (incl. the tutorial 707). Previously suppressed on 707 because conditions were stubbed; that is
    // fixed, so the real gates/patrol triggers fire natively.
    private bool ShouldSuppressCollisionTriggers() => false;

    private void ResetMissionSessionState()
    {
        _missionsSynced = false;
        _tutorialReplayDone = false;
        _objectiveStateSent = false;
        _pendingObjectiveState = false;
        _sectorReadyAtMs = 0;
        _missionSyncCharacter = null;
        _missionSyncInitialDueMs = 0;
        _missionSyncFallbackDueMs = 0;
        _objectiveStateDueMs = 0;
        _missionSyncInitialFired = false;
        _missionSyncFallbackFired = false;
        _soloConvoyInfoSent = false;
        _pendingFollowUpDialogDueMs = 0;
        _pendingFollowUpNpcTfid = default;
        _pendingFollowUpMissionIds = null;
        _pendingTurnInDialogDueMs = 0;
        _pendingTurnInNpcTfid = default;
        _pendingTurnInMissionIds = null;
        _tutorialTurnInDialogPrimed = false;
        _pendingMissionFinishDueMs = 0;
        _pendingMissionFinishId = 0;
        _pendingMissionFinishObjectiveId = 0;
        _tutorialGateFiredInZone = false;
        _tutorialGateOpened = false;
        _sectorHashPrimed = false;
        _sectorHashPrimeQueue = null;
        _sectorHashPrimeIndex = 0;
        _sectorHashPrimeComplete = false;
        _tutorialGrantDueMs = 0;
    }

    internal void CancelPendingFollowUpDialog()
    {
        _pendingFollowUpMissionIds = null;
        _pendingFollowUpDialogDueMs = 0;
        _pendingFollowUpNpcTfid = default;
        _pendingTurnInMissionIds = null;
        _pendingTurnInDialogDueMs = 0;
        _pendingTurnInNpcTfid = default;
    }

    /// <summary>
    /// Queue curated 0x20B7 (RegisterExisting=1) coids — staggered in PrepareWritePacket so grant
    /// packets are not blocked behind a burst of ~8 hash inserts (v29 ~10s perceived delay).
    /// </summary>
    private void BeginStaggeredSectorHashPrime(Character character)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (_sectorHashPrimeQueue != null)
            return;

        _sectorHashPrimeQueue = character.Map.GetTutorialSectorHashPrimeCoids();
        _sectorHashPrimeIndex = 0;
        _sectorHashPrimeComplete = _sectorHashPrimeQueue.Count == 0;
        MissionSyncLogger.Log(
            "SectorHash: stagger queue x{0} map=707 char={1} build={2}",
            _sectorHashPrimeQueue.Count,
            character.Name,
            MissionSyncBuildTag);
    }

    /// <summary>
    /// 0x20B7 two-phase → FUN_004de550/FUN_004dbef0 inserts into *(sector+0xE8F4). Required before 0x206C
    /// CVOGReaction_Lookup(*(client+0xE04)+0xE4E8) or GiveMission is a no-op (client_probe reactions=MISS).
    /// </summary>
    private void TryAdvanceSectorHashPrime(Character character, string reason)
    {
        if (_sectorHashPrimeComplete || character?.Map == null || character.Map.ContinentId != 707)
            return;

        BeginStaggeredSectorHashPrime(character);
        if (_sectorHashPrimeQueue == null || _sectorHashPrimeQueue.Count == 0)
        {
            _sectorHashPrimeComplete = true;
            return;
        }

        var sent = 0;
        SetOutgoingPacketTag($"sector-hash-{reason}");
        try
        {
            while (_sectorHashPrimeIndex < _sectorHashPrimeQueue.Count && sent < SectorHashCoidsPerTick)
            {
                character.Map.SendSectorReactionPrimeForCoid(this, _sectorHashPrimeQueue[_sectorHashPrimeIndex]);
                _sectorHashPrimeIndex++;
                sent++;
            }
        }
        finally
        {
            ClearOutgoingPacketTag();
        }

        if (_sectorHashPrimeIndex >= _sectorHashPrimeQueue.Count)
        {
            _sectorHashPrimeComplete = true;
            _sectorHashPrimed = true;
            MissionSyncLogger.Log(
                "SectorHash: InitCreateObject complete x{0} map=707 char={1} reason={2} build={3}",
                _sectorHashPrimeQueue.Count,
                character.Name,
                reason,
                MissionSyncBuildTag);
        }
    }

    internal void TryPrimeTutorialSectorHash(Character character, string reason)
    {
        if (_sectorHashPrimeComplete || character?.Map == null || character.Map.ContinentId != 707)
            return;

        BeginStaggeredSectorHashPrime(character);
        while (!_sectorHashPrimeComplete)
            TryAdvanceSectorHashPrime(character, reason);
    }

    /// <summary>
    /// Re-send all curated 0x20B7 entries before turn-in GiveMission. Server hashReady=True only
    /// means stagger finished — client_probe still reports CVOGReaction_Lookup(14137) MISS.
    /// </summary>
    internal void ForceBurstTutorialSectorHash(Character character, string reason)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        var count = character.Map.PrimeSectorObjectHash(this, reason);
        MissionSyncLogger.Log(
            "SectorHash: force burst x{0} map=707 char={1} reason={2} build={3}",
            count,
            character.Name,
            reason,
            MissionSyncBuildTag);
    }

    private bool IsTutorialGrantReady(Character character)
    {
        if (character?.Map?.ContinentId != 707)
            return true;

        // Grant only after sector hash prime complete — partial e8f4/e5c0 made 0x206C a no-op (client_probe MISS).
        return _sectorHashPrimeComplete;
    }

    /// <summary>
    /// Map 707 gate behind Rogers: trigger 17916 fires Delete 17914/17915 + UnlockContObj 17913.
    /// Retail opens only after mission 3032 when the player drives into the trigger volume — never
    /// at spawn (player spawns inside trigger geometry but has not finished 554 / accepted 3032).
    /// Collision triggers are suppressed on 707, so we replay on proximity once 3032 is active.
    /// Activator: character TFID (CVOGReaction_Lookup +0x2D0); vehicle object exists for convoy context.
    /// </summary>
    internal void TryFireTutorialGateProximityTrigger(Character character, bool logProximityFailure = false)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (!IsSectorStage3Complete)
            return;

        // Bespoke tutorial-gate path (proximity open + one-time GateDiag dump) is superseded by the
        // generic trigger/condition/variable system; disabled to stop the per-tick "Gate: waiting"
        // log spam (which was triggering disconnect alerts). Full removal pending the cleanup pass.
        return;

#pragma warning disable CS0162 // unreachable: retired bespoke gate path, kept for reference
        DumpMap707GateDiagnostics(character);

        var has3032 = character.CurrentQuests.Any(q => q.MissionId == TutorialFollowUpMissionId);
        if (!has3032)
        {
            _tutorialGateFiredInZone = false;
            return;
        }

        var vehicle = character.CurrentVehicle;
        if (vehicle?.Map == null)
            return;

        if (!character.Map.Triggers.TryGetValue(new TFID(TutorialGateTriggerCoid, false), out var trigger))
        {
            if (logProximityFailure)
            {
                MissionSyncLogger.Log(
                    "Gate: trigger {0} not in map.Triggers (count={1}) — drive to ~(235,8,137) after 3032 build={2}",
                    TutorialGateTriggerCoid,
                    character.Map.Triggers.Count,
                    MissionSyncBuildTag);
            }

            return;
        }

        if (!TryEvaluateTutorialGateProximity(vehicle, trigger, out var proximityReason, out var distance))
        {
            _tutorialGateFiredInZone = false;
            var now = Environment.TickCount64;
            if (proximityReason != null
                && (logProximityFailure || now - _lastGateProximityLogMs >= GateProximityLogIntervalMs))
            {
                _lastGateProximityLogMs = now;
                MissionSyncLogger.Log(
                    "Gate: waiting reason={0} dist={1:F1} radius={2:F1} vehicle={3} pos=({4:F1},{5:F1},{6:F1}) trigger=({7:F1},{8:F1},{9:F1}) build={10}",
                    proximityReason,
                    distance,
                    trigger.Scale,
                    vehicle.ObjectId,
                    vehicle.Position.X,
                    vehicle.Position.Y,
                    vehicle.Position.Z,
                    trigger.Position.X,
                    trigger.Position.Y,
                    trigger.Position.Z,
                    MissionSyncBuildTag);
            }

            return;
        }

        if (_tutorialGateFiredInZone)
            return;

        _tutorialGateFiredInZone = true;
        SendTutorialGateOpenReactions(character, vehicle, "proximity");
    }

    /// <summary>
    /// Mission 3032 accepted: open the bunker gate immediately. Retail also has trigger 17916 at
    /// spawn (Z≈137) but the player finishes Rogers at the gate mouth (Z≈215+) — proximity never fires.
    /// </summary>
    internal void TryFireTutorialGateOnMissionGrant(Character character, int missionId)
    {
        if (missionId != TutorialFollowUpMissionId)
            return;

        var vehicle = character?.CurrentVehicle;
        MissionSyncLogger.Log(
            "Gate: mission {0} granted -> open-on-grant vehicle={1} pos=({2:F1},{3:F1},{4:F1}) build={5}",
            missionId,
            vehicle?.ObjectId,
            vehicle?.Position.X ?? 0,
            vehicle?.Position.Y ?? 0,
            vehicle?.Position.Z ?? 0,
            MissionSyncBuildTag);

        if (!_tutorialGateFiredInZone && vehicle?.Map != null)
            SendTutorialGateOpenReactions(character, vehicle, "3032-grant");

        TryFireTutorialGateProximityTrigger(character, logProximityFailure: true);
    }

    /// <summary>
    /// One-time diagnostic: dump every trigger + gate-relevant reaction AutoCore parses for continent
    /// 707. Lets us verify the REAL gate trigger/reaction/object coids against the GhidraMCP-confirmed
    /// 0x206C contract (client looks up the reaction coid in its map object hash, calls vtbl+0x2C0).
    /// The prior gate constants (17916 / 17914,17915,17913 / wall coids) were derived pre-GhidraMCP off
    /// a 1M-line decompile and are suspect — this dump replaces guesses with parsed ground truth.
    /// </summary>
    private void DumpMap707GateDiagnostics(Character character)
    {
        if (_gateDiagDumpDone)
            return;

        var map = character.Map;
        if (map == null || map.ContinentId != 707)
            return;

        _gateDiagDumpDone = true;

        var reactionCount = map.Objects.Values.Count(o => o is Reaction);
        MissionSyncLogger.Log(
            "GateDiag: === map 707 dump START === triggers={0} objects={1} reactions={2} build={3}",
            map.Triggers.Count,
            map.Objects.Count,
            reactionCount,
            MissionSyncBuildTag);

        // All triggers (the gate trigger is among these); follow each to its reaction effects.
        foreach (var kvp in map.Triggers)
        {
            var trigger = kvp.Value;
            var tpl = trigger.Template;
            var conds = string.Join(";", tpl.Conditions.Select(c => $"{c.LeftId}{ConditionOp(c.Type)}{c.RightId}"));
            MissionSyncLogger.Log(
                "GateDiag: TRIGGER coid={0} name='{1}' pos=({2:F1},{3:F1},{4:F1}) scale={5:F1} target={6} doCond={7} allCond={8} reactions=[{9}] conds=[{10}]",
                kvp.Key.Coid,
                tpl.Name,
                trigger.Position.X,
                trigger.Position.Y,
                trigger.Position.Z,
                trigger.Scale,
                tpl.TargetType,
                tpl.DoConditionals,
                tpl.AllConditionsNeeded,
                string.Join(",", tpl.Reactions),
                conds);

            foreach (var rcoid in tpl.Reactions)
                DumpReactionDiag(map, rcoid, "  TRIG->");
        }

        // Gate-relevant reactions anywhere (catches mission/give-driven gate opens, not only trigger ones).
        foreach (var kvp in map.Objects)
        {
            if (kvp.Value is not Reaction reaction)
                continue;

            var rt = reaction.Template.ReactionType;
            if (rt is ReactionType.Delete or ReactionType.UnlockContObj or ReactionType.RelockContObj
                or ReactionType.Activate or ReactionType.Deactivate or ReactionType.Enable
                or ReactionType.Disable or ReactionType.Create)
            {
                DumpReactionDiag(map, kvp.Key.Coid, "GATEACTION");
            }
        }

        // Where are the doors we delete (17914/17915 targets)? Compare to the player-rammed gate
        // position (~Z 235) to confirm we're deleting the real gate vs the wrong objects.
        MissionSyncLogger.Log("GateDiag: --- deleted door coids (17914/17915 targets) ---");
        foreach (var coid in new long[] { 17337L, 17324L, 17325L, 17336L })
        {
            if (map.MapData.Templates.TryGetValue(coid, out var t) && t is GraphicsObjectTemplate g)
                MissionSyncLogger.Log("GateDiag:   door coid={0} loc=({1:F1},{2:F1},{3:F1}) type={4}",
                    coid, g.Location.X, g.Location.Y, g.Location.Z, t.GetType().Name);
            else
                MissionSyncLogger.Log("GateDiag:   door coid={0} not a graphics template (present={1})",
                    coid, map.MapData.Templates.ContainsKey(coid));
        }

        // Objects around the player-reported probe points (from /coords on this map).
        LogObjectsNearPoint(map, 235.8f, 8.8f, 235.6f, 25f, "RAMMED-GATE");
        LogObjectsNearPoint(map, 226.9f, 8.8f, 219.9f, 12f, "ROGERS");
        LogObjectsNearPoint(map, 327.5f, 8.7f, 181.6f, 12f, "NPC2");

        // Logic variables (conditions compare var[LeftId] OP var[RightId]; both are these ids).
        MissionSyncLogger.Log("GateDiag: --- logic variables (count={0}) ---", map.MapData.Variables.Count);
        foreach (var kvp in map.MapData.Variables.OrderBy(v => v.Key))
        {
            var v = kvp.Value;
            MissionSyncLogger.Log("GateDiag:   var id={0} name='{1}' type={2} value={3} init={4}",
                v.Id, v.Name, v.Type, v.Value, v.InitialValue);
        }

        MissionSyncLogger.Log("GateDiag: === map 707 dump END ===");
    }

    private void LogObjectsNearPoint(SectorMap map, float x, float y, float z, float radius, string label)
    {
        MissionSyncLogger.Log("GateDiag: --- objects within {0:F0}u of {1} ({2:F1},{3:F1},{4:F1}) ---",
            radius, label, x, y, z);

        var n = 0;
        foreach (var kvp in map.MapData.Templates)
        {
            if (kvp.Value is not GraphicsObjectTemplate g)
                continue;
            var dx = g.Location.X - x;
            var dy = g.Location.Y - y;
            var dz = g.Location.Z - z;
            var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (d <= radius)
            {
                MissionSyncLogger.Log("GateDiag:   tmpl coid={0} dist={1:F1} loc=({2:F1},{3:F1},{4:F1}) type={5}",
                    kvp.Key, d, g.Location.X, g.Location.Y, g.Location.Z, g.GetType().Name);
                if (++n >= 30)
                {
                    MissionSyncLogger.Log("GateDiag:   (template list truncated)");
                    break;
                }
            }
        }

        n = 0;
        foreach (var kvp in map.Objects)
        {
            var o = kvp.Value;
            var p = o.Position;
            var dx = p.X - x;
            var dy = p.Y - y;
            var dz = p.Z - z;
            var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (d <= radius)
            {
                MissionSyncLogger.Log("GateDiag:   obj coid={0} dist={1:F1} pos=({2:F1},{3:F1},{4:F1}) type={5}",
                    kvp.Key.Coid, d, p.X, p.Y, p.Z, o.GetType().Name);
                if (++n >= 30)
                {
                    MissionSyncLogger.Log("GateDiag:   (object list truncated)");
                    break;
                }
            }
        }
    }

    private void DumpReactionDiag(SectorMap map, long reactionCoid, string prefix)
    {
        if (!map.Objects.TryGetValue(new TFID(reactionCoid, false), out var obj) || obj is not Reaction reaction)
        {
            MissionSyncLogger.Log("GateDiag: {0} reaction coid={1} NOT FOUND in map.Objects", prefix, reactionCoid);
            return;
        }

        var tpl = reaction.Template;
        MissionSyncLogger.Log(
            "GateDiag: {0} reaction coid={1} name='{2}' type={3} actOnActivator={4} objIdCheck={5} gv1={6} gv2={7:F1} gv3={8} objects=[{9}] children=[{10}] missions=[{11}]",
            prefix,
            reactionCoid,
            tpl.Name,
            tpl.ReactionType,
            tpl.ActOnActivator,
            tpl.ObjectiveIDCheck,
            tpl.GenericVar1,
            tpl.GenericVar2,
            tpl.GenericVar3,
            string.Join(",", tpl.Objects),
            string.Join(",", tpl.Reactions),
            string.Join(",", tpl.Missions));
    }

    private static string ConditionOp(ConditionalType type) => type switch
    {
        ConditionalType.LessThan => "<",
        ConditionalType.GreaterThan => ">",
        ConditionalType.LessThanOrEqualTo => "<=",
        ConditionalType.GreaterThanOrEqualTo => ">=",
        ConditionalType.EqualTo => "==",
        ConditionalType.NotEqualTo => "!=",
        _ => "?",
    };

    /// <summary>
    /// Map 707 coordinate probe: stunt next to the visible gate and compare server vehicle pos,
    /// client-reported stunt vectors, trigger 17916 sphere, and wall mesh template bounds.
    /// </summary>
    internal void LogStuntGateCoordinateProbe(StuntCompletePacket packet)
    {
        var character = CurrentCharacter;
        var vehicle = character?.CurrentVehicle;
        if (character?.Map == null || vehicle == null)
            return;

        var mapId = character.Map.ContinentId;
        var vehiclePos = vehicle.Position;
        var stuntA = packet.StuntVectorA.ToVector3();
        var stuntB = packet.StuntVectorB.ToVector3();

        var headerHex = BitConverter.ToString(packet.HeaderPad).Replace("-", " ");
        var tailHex = BitConverter.ToString(packet.TailPad).Replace("-", " ");

        MissionSyncLogger.Log(
            "Stunt: 0x2063 map={0} vehicle={1} serverPos=({2:F1},{3:F1},{4:F1}) vecA=({5:F1},{6:F1},{7:F1}) vecB=({8:F1},{9:F1},{10:F1}) height={11:F2} time={12:F2} dist={13:F2} header=[{14}] tail=[{15}] build={16}",
            mapId,
            vehicle.ObjectId,
            vehiclePos.X,
            vehiclePos.Y,
            vehiclePos.Z,
            stuntA.X,
            stuntA.Y,
            stuntA.Z,
            stuntB.X,
            stuntB.Y,
            stuntB.Z,
            packet.Height,
            packet.Time,
            packet.Distance,
            headerHex,
            tailHex,
            MissionSyncBuildTag);

        if (mapId != 707)
            return;

        const float triggerX = 235.5f;
        const float triggerY = 8.2f;
        const float triggerZ = 137.5f;
        const float triggerRadius = 20f;

        var dx = vehiclePos.X - triggerX;
        var dy = vehiclePos.Y - triggerY;
        var dz = vehiclePos.Z - triggerZ;
        var triggerDist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        var insideTrigger = triggerDist <= triggerRadius;

        float wallMinX = float.MaxValue, wallMaxX = float.MinValue;
        float wallMinY = float.MaxValue, wallMaxY = float.MinValue;
        float wallMinZ = float.MaxValue, wallMaxZ = float.MinValue;
        var wallSamples = new List<string>();

        foreach (var coid in TutorialGateWallObjectCoids)
        {
            if (!character.Map.MapData.Templates.TryGetValue(coid, out var template)
                || template is not GraphicsObjectTemplate graphics)
                continue;

            var loc = graphics.Location;
            wallMinX = Math.Min(wallMinX, loc.X);
            wallMaxX = Math.Max(wallMaxX, loc.X);
            wallMinY = Math.Min(wallMinY, loc.Y);
            wallMaxY = Math.Max(wallMaxY, loc.Y);
            wallMinZ = Math.Min(wallMinZ, loc.Z);
            wallMaxZ = Math.Max(wallMaxZ, loc.Z);
            wallSamples.Add($"{coid}=({loc.X:F1},{loc.Y:F1},{loc.Z:F1})");
        }

        MissionSyncLogger.Log(
            "StuntGate: trigger17916 center=({0:F1},{1:F1},{2:F1}) radius={3:F1} vehicleDist={4:F1} inside={5} deltaZ(vehicle-trigger)={6:F1} build={7}",
            triggerX,
            triggerY,
            triggerZ,
            triggerRadius,
            triggerDist,
            insideTrigger,
            vehiclePos.Z - triggerZ,
            MissionSyncBuildTag);

        if (wallSamples.Count > 0)
        {
            MissionSyncLogger.Log(
                "StuntGate: wallBounds X=[{0:F1},{1:F1}] Y=[{2:F1},{3:F1}] Z=[{4:F1},{5:F1}] samples=[{6}] build={7}",
                wallMinX,
                wallMaxX,
                wallMinY,
                wallMaxY,
                wallMinZ,
                wallMaxZ,
                string.Join(", ", wallSamples),
                MissionSyncBuildTag);
        }

        var stuntADist = (float)Math.Sqrt(
            Math.Pow(stuntA.X - triggerX, 2)
            + Math.Pow(stuntA.Y - triggerY, 2)
            + Math.Pow(stuntA.Z - triggerZ, 2));
        MissionSyncLogger.Log(
            "StuntGate: clientVecA distToTrigger={0:F1} deltaZ(vecA-trigger)={1:F1} (if >>20, trigger Z is far south of where you stunt) build={2}",
            stuntADist,
            stuntA.Z - triggerZ,
            MissionSyncBuildTag);
    }

    private static bool TryEvaluateTutorialGateProximity(
        Vehicle vehicle,
        Trigger trigger,
        out string? failureReason,
        out float distance)
    {
        failureReason = null;
        distance = 0;

        if (vehicle.Map == null)
        {
            failureReason = "vehicle-no-map";
            return false;
        }

        if (trigger.Template.TargetType != TriggerTargetType.Vehicles
            && trigger.Template.TargetType != TriggerTargetType.Players)
        {
            failureReason = $"target-type-{trigger.Template.TargetType}";
            return false;
        }

        var distSq = vehicle.Position.DistSq(trigger.Position);
        distance = (float)Math.Sqrt(distSq);
        var radiusSq = trigger.Scale * trigger.Scale;
        if (distSq > radiusSq)
        {
            failureReason = "outside-radius";
            return false;
        }

        if (!trigger.CanTrigger(vehicle))
        {
            failureReason = "conditions-failed";
            return false;
        }

        return true;
    }

    private void SendTutorialGateOpenReactions(Character character, Vehicle vehicle, string reason)
    {
        // DISABLED: superseded by the generic trigger/condition/variable system, which fires the REAL
        // gate triggers (14097/14102) with their conditions. This bespoke path targeted the wrong gate
        // (17916 tier-doors) and ran a now-harmful pre-v63 mission re-finish. Kept for reference only.
        return;

#pragma warning disable CS0162
        if (_tutorialGateOpened)
            return;
        _tutorialGateOpened = true;

        var activator = ResolveTutorialActivator(character, variant: 0);

        ForceClearStaleTutorialMissionFromClient(character, activator);

        MissionSyncLogger.Log(
            "Gate: trigger {0} has3032=True reason={1} activator={2} vehicle={3} pos=({4:F1},{5:F1},{6:F1}) reactions=[{7}] build={8}",
            TutorialGateTriggerCoid,
            reason,
            activator,
            vehicle.ObjectId,
            vehicle.Position.X,
            vehicle.Position.Y,
            vehicle.Position.Z,
            string.Join(",", TutorialGateOpenReactions),
            MissionSyncBuildTag);

        SetOutgoingPacketTag("gate-open");
        try
        {
            SendTutorialReactionsSequentially(
                character,
                activator,
                TutorialGateOpenReactions,
                primeLogicState: true,
                reason: $"gate-{reason}");
            SendDestroyGateWallPackets();
        }
        finally
        {
            ClearOutgoingPacketTag();
        }
    }

    /// <summary>
    /// Fallback when client 0x206C reaction lookup misses — delete gate wall COIDs directly.
    /// </summary>
    private void SendDestroyGateWallPackets()
    {
        foreach (var coid in TutorialGateWallObjectCoids)
        {
            var packet = new DestroyObjectPacket(new TFID(coid, false));
            SendGamePacket(packet);
            MissionSyncLogger.Log(
                "Gate: DestroyObject wall coid={0} build={1}",
                coid,
                MissionSyncBuildTag);
        }
    }

    /// <summary>
    /// If 554 still occupies char+0x548, CVOGMission_Finish never ran and mission-tree callbacks
    /// (SetActiveObjective 714 / gate progression) stay blocked. Re-prime +0x548, finish, delete,
    /// then reaffirm 3032 before UnlockContObj/Delete reactions.
    /// </summary>
    private void ForceClearStaleTutorialMissionFromClient(Character character, TFID activator)
    {
        MissionSyncLogger.Log(
            "Gate: journal-clear 554 before open activator={0} build={1}",
            activator,
            MissionSyncBuildTag);

        SetOutgoingPacketTag("gate-journal-clear");
        try
        {
            SendTutorialMissionRemovePackets(TutorialMissionId, "gate-journal-clear");

            var finishPacket = new CompleteDynamicObjectivePacket
            {
                MissionId = TutorialMissionId,
                ObjectiveId = TutorialTurnInObjectiveId
            };
            SendGamePacket(finishPacket);
            LogMissionPacketHex("CompleteDynamicObjective(0x2070)", finishPacket);
            MissionSyncLogger.Log(
                "Gate: CompleteDynamicObjective(0x2070) mission={0} objective={1} (force CVOGMissionHash_Remove) build={2}",
                TutorialMissionId,
                TutorialTurnInObjectiveId,
                MissionSyncBuildTag);

            var deletePacket = new ObjectiveStatePacket
            {
                ObjectiveBitmask = 1u,
                MissionId = TutorialTurnInObjectiveId,
                ActiveObjectiveSequence = 0,
                State = (int)MissionObjectiveState.Delete,
                Progress = 0,
                MaxProgress = 0
            };
            SendGamePacket(deletePacket);
            LogMissionPacketHex("ObjectiveState(0x2071)", deletePacket);
            MissionSyncLogger.Log(
                "Gate: ObjectiveState(0x2071) mission={0} (objId={1}) state=Delete build={2}",
                TutorialMissionId,
                TutorialTurnInObjectiveId,
                MissionSyncBuildTag);

            var quest3032 = character.CurrentQuests.FirstOrDefault(q => q.MissionId == TutorialFollowUpMissionId);
            if (quest3032 != null)
            {
                var affirm3032 = BuildObjectiveStatePacket(character, quest3032, MissionObjectiveState.New);
                SendGamePacket(affirm3032);
                LogMissionPacketHex("ObjectiveState(0x2071)", affirm3032);
                MissionSyncLogger.Log(
                    "Gate: ObjectiveState(0x2071) mission={0} state=New (reaffirm active) build={1}",
                    TutorialFollowUpMissionId,
                    MissionSyncBuildTag);
            }

            NpcInteractHandler.PushJournalMissionList(this, character);
        }
        finally
        {
            ClearOutgoingPacketTag();
        }
    }

    /// <summary>
    /// On Rogers OK: re-run GiveMission (14137) with vehicle/char/spawn activators so
    /// CVOGMission_FinalizeAdd inserts bucket node+0x10=554, then SetActiveObjective (17935).
    /// SetActiveObjective alone only fills the list — 0x2070 Finish no-ops without bucket.
    /// </summary>
    internal void SendTutorialMissionPrimeBeforeFinish(Character character, int missionId)
    {
        // Disable legacy tutorial prime before finish as the client's progress packets
        // are now correctly mapped and synchronized via Objective ID keys.
        return;
    }

    /// <summary>
    /// Client journal can retain retail mission 714 after dual-entry picker Accept — scrub via 0x20B2.
    /// </summary>
    internal void ScrubRetailMission714FromClient(string reason)
    {
        var packet = new FailMissionPacket { MissionId = TutorialTurnInObjectiveId };
        SendGamePacket(packet);
        MissionSyncLogger.Log(
            "NpcInteract: FailMission(0x20B2) mission=714 scrub retail Biomek stub reason={0} build={1}",
            reason,
            MissionSyncBuildTag);
    }

    private void PrimeGiveMissionReactionForDialog(Character character, string reason)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        character.Map.SendSectorReactionPrimeForCoid(this, TutorialGiveMissionReaction);
        MissionSyncLogger.Log(
            "NpcInteract: turn-in GiveMission reaction prime coid={0} reason={1} build={2}",
            TutorialGiveMissionReaction,
            reason,
            MissionSyncBuildTag);

        SendTutorialGiveMissionAllActivators(character, $"{reason}-gm");
    }

    /// <summary>
    /// Ghidra turn-in: HasCompletionNode needs char+0x548 bucket instance (GiveMission+SetActive);
    /// GetMissionDialogNode(554) needs char+0x508 seeded by GiveMission ApplyObjectiveData.
    /// CVOGCharacter_GiveMission no-ops when 554 is in +0x538 — clear then re-prime on click,
    /// then wait TurnInDialogDelayMs before 0x206D so client repopulates char+0x50c.
    /// </summary>
    internal void PrepareTutorialTurnInDialogState(Character character)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (character.CompletedMissionIds.Contains(TutorialMissionId))
            return;

        if (!character.CurrentQuests.Any(q => q.MissionId == TutorialMissionId))
            return;

        SetOutgoingPacketTag("click-bucket-refresh");
        try
        {
            MissionSyncLogger.Log(
                "NpcInteract: click bucket refresh remove+GiveMission+SetActive mission={0} dialogIn={1}ms build={2}",
                TutorialMissionId,
                TurnInDialogDelayMs,
                MissionSyncBuildTag);

            SendTutorialMissionRemovePackets(TutorialMissionId, "click-bucket-clear");
            PrimeGiveMissionReactionForDialog(character, "click-bucket");
            SendSingleTutorialReaction(
                character,
                character.ObjectId,
                TutorialSetActiveObjectiveReaction,
                primeLogicState: true,
                "click-setactive");
        }
        finally
        {
            ClearOutgoingPacketTag();
        }
    }

    private void SendTutorialMissionRemovePackets(int missionId, string reason)
    {
        var removePacket = new MissionUpdatePacket
        {
            MissionId = missionId,
            AddMission = false,
            ObjectiveBitmask = 1u
        };
        SendGamePacket(removePacket);
        LogMissionPacketHex("MissionUpdate(0x205B) remove", removePacket);
        MissionSyncLogger.Log(
            "MissionSync: MissionUpdate(0x205B) mission={0} add=False reason={1} build={2}",
            missionId,
            reason,
            MissionSyncBuildTag);

        var targetObjectiveId = missionId;
        var mission = AssetManager.Instance.GetMission(missionId);
        if (mission != null && mission.Objectives.TryGetValue(0, out var objective))
        {
            targetObjectiveId = objective.ObjectiveId;
        }

        var deletePacket = new ObjectiveStatePacket
        {
            ObjectiveBitmask = 1u,
            MissionId = targetObjectiveId,
            ActiveObjectiveSequence = 0,
            State = (int)MissionObjectiveState.Delete,
            Progress = 0,
            MaxProgress = 0
        };
        SendGamePacket(deletePacket);
        LogMissionPacketHex("ObjectiveState(0x2071) Delete", deletePacket);
        MissionSyncLogger.Log(
            "MissionSync: ObjectiveState(0x2071) mission={0} (objId={1}) state=Delete reason={2} build={3}",
            missionId,
            targetObjectiveId,
            reason,
            MissionSyncBuildTag);
    }

    internal void ScheduleDelayedMissionFinish(int missionId, int objectiveId = 0)
    {
        _pendingMissionFinishId = missionId;
        _pendingMissionFinishObjectiveId = objectiveId;
        _pendingMissionFinishDueMs = Environment.TickCount64 + MissionFinishDelayMs;
        MissionSyncLogger.Log(
            "NpcInteract: scheduling CompleteDynamicObjective(0x2070) mission={0} objective={1} in {2}ms build={3}",
            missionId,
            objectiveId > 0 ? objectiveId : missionId,
            MissionFinishDelayMs,
            MissionSyncBuildTag);
    }

    internal void TrySendPendingMissionFinish()
    {
        if (_pendingMissionFinishId <= 0
            || _pendingMissionFinishDueMs <= 0
            || Environment.TickCount64 < _pendingMissionFinishDueMs)
        {
            return;
        }

        var missionId = _pendingMissionFinishId;
        var objectiveId = _pendingMissionFinishObjectiveId;
        _pendingMissionFinishId = 0;
        _pendingMissionFinishObjectiveId = 0;
        _pendingMissionFinishDueMs = 0;

        var lookupId = objectiveId > 0 ? objectiveId : missionId;
        var completePacket = new CompleteDynamicObjectivePacket
        {
            MissionId = missionId,
            ObjectiveId = lookupId
        };
        var payload = SendGamePacketAndCapture(completePacket);
        LogMissionPacketHex("CompleteDynamicObjective(0x2070)", completePacket);
        MissionSyncLogger.Log(
            "NpcInteract: CompleteDynamicObjective(0x2070) mission={0} objective={1} bytes={2} (CVOGMission_Finish -> CVOGMissionHash_Remove) build={3}",
            missionId,
            lookupId,
            payload.Length,
            MissionSyncBuildTag);

        if (missionId == TutorialMissionId)
            SendTutorialMissionRemovePackets(missionId, "post-2070-fallback");

        if (CurrentCharacter != null)
            NpcInteractHandler.PushJournalMissionList(this, CurrentCharacter);
    }

    internal void ScheduleFollowUpMissionDialog(TFID npcTfid, IReadOnlyList<int> missionIds)
    {
        if (missionIds == null || missionIds.Count == 0)
            return;

        _pendingFollowUpNpcTfid = npcTfid;
        _pendingFollowUpMissionIds = missionIds.ToList();
        _pendingFollowUpDialogDueMs = Environment.TickCount64 + FollowUpDialogDelayMs;
    }

    /// <summary>
    /// Re-push GiveMission before 0x206D turn-in so char+0x548 has the active instance.
    /// Ghidra: empty turn-in UI = mission missing from +0x548 at Net_HandleNpcMissionDialog_0x206D.
    /// Always re-sends (even if grant already dispatched) — client collision may have fired
    /// SetActiveObjective 17935 before our scheduled grant, leaving +0x548 empty.
    /// </summary>
    /// <summary>
    /// Char-only GiveMission before 0x206D so char+0x548 bucket key is mission id (554), not
    /// objective seq (714). Ghidra Net_HandleNpcMissionDialog_0x206D: node+0x10 == packet id.
    /// </summary>
    /// <summary>
    /// 0x205B add before turn-in dialog. 0x206D packet lookup id may be objective 714 when bucket
    /// is SetActive-only; server completion still uses mission 554 (0x206E maps client echo 714→554).
    /// </summary>
    internal void SendTutorialMissionDialogAffirm(Character character)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        var addPacket = new MissionUpdatePacket
        {
            MissionId = TutorialMissionId,
            AddMission = true,
            ObjectiveBitmask = 1u
        };
        SendGamePacket(addPacket);
        LogMissionPacketHex("MissionUpdate(0x205B) add", addPacket);
        MissionSyncLogger.Log(
            "NpcInteract: pre-dialog MissionUpdate(0x205B) mission={0} add=True (affirm before 0x206D) build={1}",
            TutorialMissionId,
            MissionSyncBuildTag);
    }

    internal void PrimeTutorialMissionForTurnInDialog(Character character, string reason)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (character.CompletedMissionIds.Contains(TutorialMissionId))
            return;

        if (_pendingTurnInDialogDueMs > 0
            && Environment.TickCount64 < _pendingTurnInDialogDueMs)
        {
            MissionSyncLogger.Log(
                "NpcInteract: turn-in dialog already scheduled in {0}ms — skip re-prime reason={1} build={2}",
                Math.Max(0, _pendingTurnInDialogDueMs - Environment.TickCount64),
                reason,
                MissionSyncBuildTag);
            return;
        }

        var missionAlreadyActive = character.CurrentQuests.Any(q => q.MissionId == TutorialMissionId);

        MissionSyncLogger.Log(
            "NpcInteract: pre-dialog prime mission={0} hashReady={1} primed={2} active={3} reason={4} build={5}",
            TutorialMissionId,
            _sectorHashPrimeComplete,
            _tutorialTurnInDialogPrimed,
            missionAlreadyActive,
            reason,
            MissionSyncBuildTag);

        SetOutgoingPacketTag("rogers-pre-dialog-prime");
        try
        {
            if (!_tutorialTurnInDialogPrimed && !_sectorHashPrimed)
                ForceBurstTutorialSectorHash(character, $"{reason}-pre-dialog-burst");

            // CVOGCharacter_GiveMission @ 0x005327c0 returns immediately when mission 554 is
            // already in char+0x538 — re-prime only corrupts +0x508 dialog map timing.
            if (!missionAlreadyActive)
            {
                PrimeGiveMissionReactionForDialog(
                    character,
                    _tutorialTurnInDialogPrimed ? $"{reason}-pre-dialog-lite" : $"{reason}-pre-dialog");
            }
            else
            {
                MissionSyncLogger.Log(
                    "NpcInteract: skip GiveMission re-prime — 554 already in char+0x538; 0x206D ApplyDialogContext only build={0}",
                    MissionSyncBuildTag);
            }

            _tutorialTurnInDialogPrimed = true;
        }
        finally
        {
            ClearOutgoingPacketTag();
        }
    }

    internal bool ScheduleTutorialGrantBeforeDialog(
        Character character,
        TFID npcTfid,
        IReadOnlyList<int> missionIds,
        string reason)
    {
        // REVERTED v61 re-prime (2026-06-24): the v61 attempt (remove -> GiveMission 14137 -> SetActive
        // 17935 -> delayed 0x206D) is the RIGHT STRUCTURE but is BLOCKED — fixed-probe proved reaction
        // 14137 (GiveMission) is a MISS in the client reaction registry (sector+0xe4e8 context = 0), so
        // CVOGMission_FinalizeAdd never runs and the bucket only ever gets the objective-id key (714),
        // never the mission-id key (554) the 0x206D dialog needs. The re-prime therefore can't seed the
        // dialog yet AND its SetActive path re-fires the "Speak with Rogers" toast / reaction bursts
        // (observed to trigger spurious side-effects). Disabled until client reaction registration
        // (14137/17935 into sector+0xe8f4) is fixed — see STEP 20 in memory. Clean baseline restored.
        return false;
    }

    private void SchedulePendingTurnInDialog(TFID npcTfid, IReadOnlyList<int> missionIds)
    {
        _pendingTurnInNpcTfid = npcTfid;
        _pendingTurnInMissionIds = missionIds.ToList();
        _pendingTurnInDialogDueMs = Environment.TickCount64 + TurnInDialogDelayMs;
        MissionSyncLogger.Log(
            "NpcInteract: scheduling turn-in NpcMissionDialog(0x206D) missions=[{0}] in {1}ms build={2}",
            string.Join(',', missionIds),
            TurnInDialogDelayMs,
            MissionSyncBuildTag);
    }

    internal void TrySendPendingTurnInDialog()
    {
        if (_pendingTurnInMissionIds == null
            || _pendingTurnInDialogDueMs <= 0
            || Environment.TickCount64 < _pendingTurnInDialogDueMs
            || CurrentCharacter == null)
        {
            return;
        }

        var missions = _pendingTurnInMissionIds;
        var npcTfid = _pendingTurnInNpcTfid;
        _pendingTurnInMissionIds = null;
        _pendingTurnInDialogDueMs = 0;

        NpcInteractHandler.SendDelayedTurnInDialog(this, CurrentCharacter, npcTfid, missions);
    }

    internal void TrySendPendingFollowUpDialog()
    {
        if (_pendingFollowUpMissionIds == null
            || _pendingFollowUpDialogDueMs <= 0
            || Environment.TickCount64 < _pendingFollowUpDialogDueMs
            || CurrentCharacter == null)
        {
            return;
        }

        var missions = _pendingFollowUpMissionIds;
        var npcTfid = _pendingFollowUpNpcTfid;
        _pendingFollowUpMissionIds = null;
        _pendingFollowUpDialogDueMs = 0;

        NpcInteractHandler.SendDelayedTurnInDialog(this, CurrentCharacter, npcTfid, missions);
    }

    /// <summary>
    /// OFF: 0x800D crashes even with 0x354-byte padding. FUN_004bb280(1,…) likely resolves the
    /// character TFID to a character object, then FUN_005752c0 treats it as a convoy → AV @ 0x811BAC.
    /// Needs retail convoy TFID + per-member 0xC4 blocks reversed before re-enable.
    /// </summary>
    internal void SendSoloConvoyFullInfo(Character character, string reason)
    {
        if (character == null || _soloConvoyInfoSent)
            return;

        _soloConvoyInfoSent = true;
        MissionSyncLogger.Log(
            "MissionSync: ConvoyFullInfo(0x800D) OFF char={0} reason={1}",
            character.Name,
            reason);
    }

    private void ScheduleMissionSync(Character character)
    {
        ResetMissionSessionState();

        // No DB persistence yet — drop stale in-memory tutorial state on each sector entry
        // so relog/re-enter does not soft-lock grant (ObjectManager caches Character).
        if (character.Map?.ContinentId == 707)
        {
            character.CompletedMissionIds.Remove(TutorialMissionId);
            character.TutorialGiveMissionDispatched = false;
            character.CurrentQuests.RemoveAll(q => q.MissionId == TutorialMissionId);
        }

        _sectorReadyAtMs = Environment.TickCount64;
        _missionSyncCharacter = character;
        _missionSyncInitialDueMs = _sectorReadyAtMs + MissionSyncInitialDelayMs;
        _missionSyncFallbackDueMs = _sectorReadyAtMs + MissionSyncFallbackMs;

        if (character.Map?.ContinentId == 707)
        {
            BeginStaggeredSectorHashPrime(character);
            _tutorialGrantDueMs = _sectorReadyAtMs + TutorialGrantAfterStage3Ms;
        }

        NetworkBurstLogger.LogEvent(
            PlayerCoid,
            character.Name,
            $"sectorReady map={character.Map?.ContinentId} grantIn={TutorialGrantAfterStage3Ms}ms fallback={MissionSyncInitialDelayMs}ms");
    }

    internal void TryRunScheduledMissionSync()
    {
        if (_missionSyncCharacter == null)
            return;

        var now = Environment.TickCount64;
        var isTutorial = _missionSyncCharacter.Map?.ContinentId == 707;

        if (isTutorial && !_tutorialReplayDone)
        {
            TryAdvanceSectorHashPrime(_missionSyncCharacter, "tick");

            if (!_missionSyncInitialFired
                && _tutorialGrantDueMs > 0
                && now >= _tutorialGrantDueMs
                && IsTutorialGrantReady(_missionSyncCharacter))
            {
                _missionSyncInitialFired = true;
                SyncMissionsToClient(_missionSyncCharacter, reason: "early", sendObjectiveState: false);
                return;
            }
        }

        if (!_missionSyncInitialFired && now >= _missionSyncInitialDueMs)
        {
            _missionSyncInitialFired = true;
            SyncMissionsToClient(_missionSyncCharacter, reason: "scheduled", sendObjectiveState: false);
            return;
        }

        if (!_missionSyncFallbackFired && _missionSyncInitialFired && now >= _missionSyncFallbackDueMs)
        {
            _missionSyncFallbackFired = true;
            _missionSyncFallbackDueMs = long.MaxValue;
            SyncMissionsToClient(_missionSyncCharacter, reason: "fallback", sendObjectiveState: false);
        }
    }

    internal void TrySendPendingObjectiveState()
    {
        if (!_pendingObjectiveState || _objectiveStateSent || CurrentCharacter == null)
            return;

        if (_objectiveStateDueMs > 0 && Environment.TickCount64 < _objectiveStateDueMs)
            return;

        _pendingObjectiveState = false;
        _objectiveStateDueMs = 0;
        if (CurrentCharacter.CurrentQuests.Count == 0)
            return;

        SendObjectiveStatePackets(CurrentCharacter, "post-reaction");
    }

    private void OnPlayerVehicleMoved()
    {
        if (_tutorialReplayDone || CurrentCharacter == null)
            return;

        var elapsed = Environment.TickCount64 - _sectorReadyAtMs;
        if (elapsed < MissionSyncMinDelayMs)
            return;

        var isTutorial = CurrentCharacter.Map?.ContinentId == 707;
        if (isTutorial)
        {
            TryAdvanceSectorHashPrime(CurrentCharacter, "movement");

            if (_missionSyncInitialFired || _tutorialReplayDone)
                return;

            if (!IsTutorialGrantReady(CurrentCharacter))
                return;

            _missionSyncInitialFired = true;
            MissionSyncLogger.Log(
                "MissionSync: movement grant char={0} elapsed={1}ms hashReady={2} build={3}",
                CurrentCharacter.Name,
                elapsed,
                _sectorHashPrimeComplete,
                MissionSyncBuildTag);
        }
        else if (_missionsSynced)
        {
            return;
        }

        SyncMissionsToClient(CurrentCharacter, reason: "movement", sendObjectiveState: false);
    }

    public void RequestMissionJournalSync(bool force = true)
    {
        if (CurrentCharacter == null)
            return;

        if (_tutorialReplayDone)
        {
            if (!_objectiveStateSent && CurrentCharacter.CurrentQuests.Count > 0)
                SendObjectiveStatePackets(CurrentCharacter, "journal-first");
            return;
        }

        SyncMissionsToClient(CurrentCharacter, force, "journal", sendObjectiveState: true);
    }

    private void SyncMissionsToClient(
        Character character,
        bool force = false,
        string reason = "scheduled",
        bool sendObjectiveState = true)
    {
        if (character == null)
            return;

        if (_tutorialReplayDone && reason == "journal")
        {
            if (!_objectiveStateSent && character.CurrentQuests.Count > 0)
                SendObjectiveStatePackets(character, "journal");
            return;
        }

        if (_tutorialReplayDone && !force)
            return;

        if (_missionsSynced && !force)
            return;

        // Tutorial map always gets a 12s fallback retry; don't mark synced until fallback window passes.
        if (!force && character.Map?.ContinentId != 707)
            _missionsSynced = true;

        MissionSyncLogger.Log(
            "MissionSync START char={0} coid={1} quests={2} reason={3} force={4} objState={5} replayDone={6}",
            character.Name,
            character.ObjectId.Coid,
            character.CurrentQuests.Count,
            reason,
            force,
            sendObjectiveState,
            _tutorialReplayDone);

        SendSoloConvoyFullInfo(character, reason);

        if (reason == "fallback")
        {
            RetryTutorialGiveMission(character, reason);
            _missionsSynced = true;
        }
        else if (!_tutorialReplayDone)
            SendTutorialMissionReactions(character, reason);

        // After GiveMission lands in char+0x548, 0x2071 New refreshes journal UI (CVOGJournal_RefreshUI @ 0x2071 tail).
        // Requires client+0xE98 (map 707 stage3 sets UsingVehicle=false). Never send 0x2071 before grant.
        if (character.Map?.ContinentId == 707)
        {
            if (character.TutorialGiveMissionDispatched && character.CurrentQuests.Count > 0)
            {
                _pendingObjectiveState = true;
                _objectiveStateDueMs = Environment.TickCount64 + 400;
                MissionSyncLogger.Log(
                    "MissionSync: scheduled 0x2071 journal refresh in 400ms char={0} reason={1} build={2}",
                    character.Name,
                    reason,
                    MissionSyncBuildTag);
            }
            else
                _objectiveStateSent = true;
        }

        MissionSyncLogger.Log(
            "MissionSync DONE char={0} reason={1} build={2}",
            character.Name,
            reason,
            MissionSyncBuildTag);
    }

    private static IReadOnlyList<long> BuildTutorialLoadReactions(SectorMap map)
    {
        var ordered = map.GetPerPlayerLoadReactionCoids();
        if (ordered.Count == 0)
            return [TutorialGiveMissionReaction];

        var batch = new List<long>();
        foreach (var coid in ordered)
        {
            batch.Add(coid);
            if (coid == TutorialGiveMissionReaction)
                break;
        }

        if (batch.Count == 0 || batch[^1] != TutorialGiveMissionReaction)
            batch.Add(TutorialGiveMissionReaction);

        return batch;
    }

    private static TFID ResolveTutorialActivator(Character character, int variant)
    {
        var spawnOwner = character.Map?.GetPlayerSpawnOwnerCoid() ?? 1;
        return variant switch
        {
            // Vehicle-first: client+0xE98 NULL in combat maps; GiveMission +0x2D0 resolves vehicle → character.
            0 => character.CurrentVehicle?.ObjectId ?? character.ObjectId,
            1 => character.ObjectId,
            2 => new TFID(spawnOwner, true),
            _ => character.CurrentVehicle?.ObjectId ?? character.ObjectId
        };
    }

    /// <summary>
    /// Primary tutorial grant: char TFID + GiveMission 14137 only. PerPlayerLoad / SetActiveObjective
    /// already ran client-side; extra 0x206C leaves bucket key=714 (objective) not 554 (mission id).
    /// </summary>
    private void SendTutorialGiveMissionCharOnly(Character character, string reason)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (!IsTutorialGrantReady(character))
        {
            MissionSyncLogger.Log(
                "MissionSync: defer char GiveMission char={0} reason={1} hashReady={2} idx={3}/{4} build={5}",
                character.Name,
                reason,
                _sectorHashPrimeComplete,
                _sectorHashPrimeIndex,
                _sectorHashPrimeQueue?.Count ?? 0,
                MissionSyncBuildTag);
            return;
        }

        var activator = character.ObjectId;

        MissionSyncLogger.Log(
            "MissionSync: char-only GiveMission coid={0} activator={1} vehicle={2} reason={3} build={4}",
            TutorialGiveMissionReaction,
            activator,
            character.CurrentVehicle?.ObjectId,
            reason,
            MissionSyncBuildTag);

        SetOutgoingPacketTag($"mission-grant-{reason}");
        try
        {
            SendSingleTutorialReaction(
                character,
                activator,
                TutorialGiveMissionReaction,
                primeLogicState: true,
                $"{reason}-gm-char");
        }
        finally
        {
            ClearOutgoingPacketTag();
        }

        character.TutorialGiveMissionDispatched = true;
        TrackTutorialMissionOnServer(character);
    }

    /// <summary>
    /// Push PerPlayerLoad + GiveMission + SetActiveObjective via count=1 0x206C packets.
    /// Ghidra: batched 0x206C can leave SetActiveObjective ahead of GiveMission; only the list
    /// side of char+0x548 updates while bucket (node+0x10 mission id) stays empty → 0x206D/0x2070 miss.
    /// Prime each GiveMission / SetActiveObjective with 0x206B LogicStateChange (retry path pattern).
    /// </summary>
    private void SendTutorialClientGrant(
        Character character,
        string reason,
        bool includeSetActiveObjective,
        int activatorVariant = 0)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        TryAdvanceSectorHashPrime(character, $"grant-{reason}");
        if (!IsTutorialGrantReady(character))
        {
            MissionSyncLogger.Log(
                "MissionSync: defer grant hash char={0} reason={1} idx={2}/{3} build={4}",
                character.Name,
                reason,
                _sectorHashPrimeIndex,
                _sectorHashPrimeQueue?.Count ?? 0,
                MissionSyncBuildTag);
            return;
        }

        var loadReactions = BuildTutorialLoadReactions(character.Map);
        var activator = ResolveTutorialActivator(character, activatorVariant);
        var sequence = new List<long>(loadReactions);
        if (includeSetActiveObjective)
            sequence.Add(TutorialSetActiveObjectiveReaction);

        MissionSyncLogger.Log(
            "MissionSync: client grant 0x206C x{0} (one-per-packet) char={1} activator={2} vehicle={3} reason={4} coids=[{5}] build={6}",
            sequence.Count,
            character.Name,
            activator,
            character.CurrentVehicle?.ObjectId,
            reason,
            string.Join(",", sequence),
            MissionSyncBuildTag);

        SetOutgoingPacketTag($"mission-grant-{reason}");
        try
        {
            SendTutorialReactionsSequentially(
                character,
                activator,
                sequence,
                primeLogicState: true,
                reason);
        }
        finally
        {
            ClearOutgoingPacketTag();
        }

        character.TutorialGiveMissionDispatched = true;
        TrackTutorialMissionOnServer(character);
    }

    /// <summary>
    /// One reaction per 0x206C packet. GiveMission fans out across vehicle/char/spawn activators.
    /// </summary>
    private void SendTutorialReactionsSequentially(
        Character character,
        TFID activator,
        IReadOnlyList<long> reactionCoids,
        bool primeLogicState,
        string reason)
    {
        foreach (var reactionCoid in reactionCoids)
        {
            if (reactionCoid == TutorialGiveMissionReaction)
            {
                for (var variant = 0; variant < GiveMissionActivatorVariants; variant++)
                {
                    var grantActivator = ResolveTutorialActivator(character, variant);
                    SendSingleTutorialReaction(
                        character,
                        grantActivator,
                        reactionCoid,
                        primeLogicState,
                        $"{reason}-gm-v{variant}");
                }
            }
            else
            {
                SendSingleTutorialReaction(
                    character,
                    activator,
                    reactionCoid,
                    primeLogicState,
                    reason);
            }
        }
    }

    /// <summary>
    /// Stage3 experiment: fire GiveMission in the gap after CreateCharacterExtended (UsingVehicle=false)
    /// and before CreateVehicleExtended — the ~100ms on-foot window before the client re-mounts.
    /// Hypothesis: client mission grant may only run while local char is active, not after vehicle packet.
    /// </summary>
    internal void TrySendStage3HumanFlashGiveMission(Character character)
    {
        if (character?.Map == null || character.Map.ContinentId != 707)
            return;

        if (character.CompletedMissionIds.Contains(TutorialMissionId))
            return;

        MissionSyncLogger.Log(
            "Stage3: human-flash gap GiveMission coid={0} activators=char,spawn,vehicle (before vehicle packet) charTfid={1} vehicleTfid={2} build={3}",
            TutorialGiveMissionReaction,
            character.ObjectId,
            character.CurrentVehicle?.ObjectId,
            MissionSyncBuildTag);

        SetOutgoingPacketTag("stage3-human-flash-gm");
        try
        {
            // Char-first during on-foot window; then spawn owner; vehicle last before mount packet.
            SendSingleTutorialReaction(
                character,
                ResolveTutorialActivator(character, variant: 1),
                TutorialGiveMissionReaction,
                primeLogicState: true,
                "stage3-human-flash-char");

            SendSingleTutorialReaction(
                character,
                ResolveTutorialActivator(character, variant: 2),
                TutorialGiveMissionReaction,
                primeLogicState: true,
                "stage3-human-flash-spawn");

            SendSingleTutorialReaction(
                character,
                ResolveTutorialActivator(character, variant: 0),
                TutorialGiveMissionReaction,
                primeLogicState: true,
                "stage3-human-flash-vehicle");
        }
        finally
        {
            ClearOutgoingPacketTag();
        }
    }

    internal void SendTutorialGiveMissionAllActivators(Character character, string reason)
    {
        for (var variant = 0; variant < GiveMissionActivatorVariants; variant++)
        {
            var activator = ResolveTutorialActivator(character, variant);
            SendSingleTutorialReaction(
                character,
                activator,
                TutorialGiveMissionReaction,
                primeLogicState: true,
                $"{reason}-gm-v{variant}");
        }
    }

    private void SendSingleTutorialReaction(
        Character character,
        TFID activator,
        long reactionCoid,
        bool primeLogicState,
        string reason)
    {
        var needsPrime = primeLogicState
            && reactionCoid is TutorialGiveMissionReaction or TutorialSetActiveObjectiveReaction;

        if (needsPrime)
        {
            character.Map.SendLogicStateChange(
                this,
                reactionCoid,
                activator,
                singleClientOnly: false);
        }

        character.Map.SendGroupReactionCall(
            this,
            activator,
            [reactionCoid],
            singleClientOnly: false);

        MissionSyncLogger.Log(
            "MissionSync: 0x206C count=1 coid={0} activator={1} primed206B={2} reason={3}",
            reactionCoid,
            activator,
            needsPrime,
            reason);
    }

    private static bool ShouldSkipTutorialClientGrant(Character character, string reason, out string skipDetail)
    {
        skipDetail = null;
        if (character.Map?.ContinentId != 707)
            return true;

        if (character.CompletedMissionIds.Contains(TutorialMissionId))
        {
            skipDetail = $"mission {TutorialMissionId} completed";
            return true;
        }

        return false;
    }

    private void SendTutorialMissionReactions(Character character, string reason)
    {
        if (_tutorialReplayDone)
            return;

        if (ShouldSkipTutorialClientGrant(character, reason, out var skipDetail))
        {
            _tutorialReplayDone = true;
            if (skipDetail != null)
            {
                MissionSyncLogger.Log(
                    "MissionSync: skip tutorial 0x206C char={0} reason={1} ({2}) build={3}",
                    character.Name,
                    reason,
                    skipDetail,
                    MissionSyncBuildTag);
            }

            return;
        }

        var loadReactions = BuildTutorialLoadReactions(character.Map);
        var activator = ResolveTutorialActivator(character, variant: 0);
        var spawnOwner = character.Map.GetPlayerSpawnOwnerCoid();

        MissionSyncLogger.Log(
            "MissionSync: send tutorial 0x206C x{0} char={1} activator={2} vehicle={3} spawnOwner={4} reason={5} quests_before={6} coids=[{7}]",
            loadReactions.Count,
            character.Name,
            activator,
            character.CurrentVehicle?.ObjectId,
            spawnOwner,
            reason,
            character.CurrentQuests.Count,
            string.Join(",", loadReactions));

        // Authentic data-driven grant (supersedes the hardcoded 14137/554 replay + TrackTutorialMissionOnServer):
        // fire the map's onstart per-player GiveMission reaction(s) through the normal reaction path with the
        // CHARACTER as activator (the char TFID seeds the client's +0x508/+0x548 mission buckets — the proven
        // grant path). HandleGiveMission grants+tracks server-side from the reaction's gv1 (554 on 707, the race
        // starter on the Biomek/Mutant maps); TriggerReactionsInternal forwards the 0x206C GroupReactionCall with
        // the correct activator TFID now that the boost-pad serialization fix landed. One mechanism, every race.
        character.Map.FireOnLoadPlayerMissions(character);
        character.TutorialGiveMissionDispatched = true;
        _tutorialReplayDone = true;
        MissionSyncLogger.Log(
            "MissionSync: tutorial grant sent activator={0} char-only GiveMission build={1}",
            character.ObjectId,
            MissionSyncBuildTag);

        NetworkBurstLogger.LogEvent(
            PlayerCoid,
            character.Name,
            $"missionSync reason={reason} load={loadReactions.Count}+obj");
    }

    /// <summary>
    /// Second-chance grant if the initial 0x206C batch did not execute client-side.
    /// Tries flat 0x206B and alternate activator TFIDs (+0x2D0 target resolution).
    /// </summary>
    private void RetryTutorialGiveMission(Character character, string reason)
    {
        if (character.Map?.ContinentId != 707)
            return;

        if (ShouldSkipTutorialClientGrant(character, reason, out var skipDetail))
        {
            MissionSyncLogger.Log(
                "MissionSync: skip GiveMission retry char={0} reason={1} ({2}) build={3}",
                character.Name,
                reason,
                skipDetail ?? "not tutorial map",
                MissionSyncBuildTag);
            return;
        }

        MissionSyncLogger.Log(
            "MissionSync: retry GiveMission char={0} reason={1} vehicle={2} spawnOwner={3}",
            character.Name,
            reason,
            character.CurrentVehicle?.ObjectId,
            character.Map.GetPlayerSpawnOwnerCoid());

        SendTutorialGiveMissionCharOnly(character, $"{reason}-retry-char");

        for (var variant = 0; variant <= 2; variant++)
        {
            if (variant == 1)
                continue;

            if (!IsTutorialGrantReady(character))
                continue;

            var activator = ResolveTutorialActivator(character, variant);
            SetOutgoingPacketTag($"mission-retry-{reason}-v{variant}");
            try
            {
                SendSingleTutorialReaction(
                    character,
                    activator,
                    TutorialGiveMissionReaction,
                    primeLogicState: true,
                    $"{reason}-retry-gm-v{variant}");
            }
            finally
            {
                ClearOutgoingPacketTag();
            }
        }

        MissionSyncLogger.Log(
            "MissionSync: GiveMission retry sent (activator variants 0,2) reason={0} build={1}",
            reason,
            MissionSyncBuildTag);
    }

    private void SendObjectiveStatePackets(Character character, string reason)
    {
        if (_objectiveStateSent || character.CurrentQuests.Count == 0)
            return;

        SetOutgoingPacketTag($"objective-{reason}");
        try
        {
            foreach (var quest in character.CurrentQuests)
            {
                if (character.CompletedMissionIds.Contains(quest.MissionId))
                    continue;

                var objectivePacket = BuildObjectiveStatePacket(character, quest, MissionObjectiveState.New);
                SendGamePacket(objectivePacket);
                LogMissionPacketHex("ObjectiveState(0x2071)", objectivePacket);
                MissionSyncLogger.Log(
                    "MissionSync: ObjectiveState(0x2071) mission={0} obj={1} state=New bitmask=0x{2:X} progress={3}/{4} reason={5}",
                    quest.MissionId,
                    quest.ActiveObjectiveSequence,
                    objectivePacket.ObjectiveBitmask,
                    objectivePacket.Progress,
                    objectivePacket.MaxProgress,
                    reason);
            }
        }
        finally
        {
            ClearOutgoingPacketTag();
        }

        _objectiveStateSent = true;
    }

    /// <summary>
    /// Server-side quest tracking only when we actually send the GiveMission grant.
    /// Do not call from journal sync / objective defer paths — that re-adds after fail or complete.
    /// </summary>
    private static void TrackTutorialMissionOnServer(Character character)
    {
        if (character.Map?.ContinentId != 707)
            return;

        if (character.CompletedMissionIds.Contains(TutorialMissionId))
            return;

        if (character.CurrentQuests.Any(q => q.MissionId == TutorialMissionId))
            return;

        var quest = new CharacterQuest(TutorialMissionId, 0);
        quest.PopulateFromAssets();
        character.CurrentQuests.Add(quest);
        Logger.WriteLog(LogType.Debug,
            "MissionSync: server-tracked tutorial mission {0} for {1}",
            TutorialMissionId,
            character.Name);
        MissionSyncLogger.Log(
            "MissionSync: server-tracked mission {0} for {1}",
            TutorialMissionId,
            character.Name);
    }

    private static void LogMissionPacketHex(string label, BasePacket packet)
    {
        using var stream = new MemoryStream(64);
        using var writer = new BinaryWriter(stream);
        writer.Write((int)packet.Opcode);
        packet.Write(writer);
        stream.SetLength(stream.Position);

        var hex = new StringBuilder((int)stream.Length * 3);
        foreach (var b in stream.ToArray())
            hex.Append(b.ToString("X2")).Append(' ');

        MissionSyncLogger.Log("MissionSync HEX {0}: {1}", label, hex.ToString().TrimEnd());
    }

    private static ObjectiveStatePacket BuildObjectiveStatePacket(
        Character character,
        CharacterQuest quest,
        MissionObjectiveState state)
    {
        var seq = quest.ActiveObjectiveSequence;
        var missionId = quest.MissionId;
        var mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission != null && mission.Objectives.TryGetValue(seq, out var objective))
        {
            missionId = objective.ObjectiveId;
        }

        return new ObjectiveStatePacket
        {
            ObjectiveBitmask = 1u << seq,
            MissionId = missionId,
            ActiveObjectiveSequence = seq,
            State = (int)state,
            Progress = quest.ObjectiveProgress[seq],
            MaxProgress = quest.ObjectiveMax[seq]
        };
    }
}