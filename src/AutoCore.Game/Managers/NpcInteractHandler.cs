namespace AutoCore.Game.Managers;

using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Mission;
using AutoCore.Game.Mission.Requirements;
using AutoCore.Game.Packets.Global;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Utils;

public static class NpcInteractHandler
{
    // R7 Stage 0: tutorial mission ids + chain now live in the single-source-of-truth TutorialMissionProfile
    // (was duplicated here and in TNLConnection.Missions). Dead const RogersNpcCbid (2477) removed.

    private static Dictionary<int, List<int>> _missionsByNpc;
    private static readonly object IndexLock = new();

    // R6 interact-range gate (RE-VERIFIED: data/re_reports/dat_25f_usecases.md + r6_pressx_range_correction.md).
    // The AUTHENTIC object-interaction range is the "Press X to interact" prompt scan = 15.0 units
    // (UpdateContextSensitiveAction @0x9210e0 -> UseMissionObject @0x930d70). The 25.0 constant (DAT_00aaa6fc) is
    // NOT an interact range: across all 25 of its xrefs it is a GENERIC CATCH-ALL proximity number — dominantly the
    // mouse cursor SELECT/pick reach (SetHardTarget, no packet), plus the NPC/vendor dialog "walk-away" auto-close
    // leash, patrol AutoCompleteDistance, culling/camera/options defaults, even a creature turn-RATE; it gates a real
    // use exactly once, and only for a generic non-objective click.
    //
    // POLICY: mouse-click and Press-X interactions are in LOCKSTEP — one uniform interact range, no arbitrary split.
    // The client's interact FUNCTION (FindInteractionObject @0x9197a0) is a clean DistSq < 15^2 check with NO leeway
    // constant and NO bounding radius — BUT it measures the PLAYER from vtable+0x1a0, a point offset FORWARD of the
    // vehicle center (car geometry). So its effective threshold from the vehicle center slides with heading: ~15
    // sideways up to ~18 nose-on (live-measured toast fade 16.6..17.9 at different angles). A flat server constant
    // can't match an angle-dependent client. FIX: keep the honest 15 and instead measure from the SAME forward
    // car-point the client uses (vehicle center + forward * VehicleForwardMeasureOffset). Forward reuses the
    // battle-tested cone-fire convention (rotated local +Z; see Vehicle.AcquireFireTargets), so server & client agree
    // at EVERY heading. The offset magnitude is a live-tunable estimate (~3, from the nose-on ~17.9 observation).
    internal const float ClientPressXInteractRange = 15f;    // literal client interact constant (FindInteractionObject 15^2)
    internal const float ClientCursorSelectReach = 25f;      // DAT_00aaa6fc: generic proximity catch-all, NOT interact
    internal const float VehicleForwardMeasureOffset = 3f;   // client measures ~3 units forward of vehicle center; tune
                                                             // if nose-on still mismatches (raise) or sideways rejects (lower)
    internal const float MaxInteractDistance = ClientPressXInteractRange; // 15, measured from the car-forward point below

    /// <summary>
    /// R6: the point to measure interaction distance FROM. The client's Press-X scan measures from a point offset
    /// FORWARD of the vehicle center (car geometry, vtable+0x1a0), not the center — so to agree with the client at
    /// every heading the server measures from vehicle center + forward * <see cref="VehicleForwardMeasureOffset"/>.
    /// Forward is the vehicle's ground-plane facing from its live rotation, using the SAME convention as the
    /// front-cone fire (Vehicle.AcquireFireTargets: rotated local +Z axis). Falls back to the raw position when there
    /// is no vehicle or a degenerate/near-vertical facing.
    /// </summary>
    internal static Vector3 GetInteractMeasurePoint(Character character)
    {
        var vehicle = character.CurrentVehicle;

        // In a TOWN the player is ON FOOT — the vehicle ghost is filtered out of town maps
        // (SectorMap.ObjectsInRange), so the car stays parked at the town entry and its position is stale
        // (~90+ units from where the character actually walked → every interaction fails the range check).
        // Measure from the CHARACTER on foot there; the car-forward point only applies when actually driving.
        if (vehicle == null || (character.Map?.MapData.ContinentObject.IsTown ?? false))
            return character.Position;

        var basePos = vehicle.Position;
        var rot = vehicle.Rotation;
        // Vehicle forward in the XZ ground plane = rotated local +Z axis (identical to Vehicle.AcquireFireTargets).
        float fx = 2f * (rot.X * rot.Z + rot.W * rot.Y);
        float fz = 1f - 2f * (rot.X * rot.X + rot.Y * rot.Y);
        float len = (float)System.Math.Sqrt(fx * fx + fz * fz);
        if (len < 1e-4f)
            return basePos;

        fx /= len;
        fz /= len;
        return new Vector3(
            basePos.X + fx * VehicleForwardMeasureOffset,
            basePos.Y,
            basePos.Z + fz * VehicleForwardMeasureOffset);
    }

    public static void HandleUseObject(TNLConnection conn, UseObjectPacket packet)
    {
        var character = conn.CurrentCharacter;
        if (character?.Map == null)
            return;

        // The 0x2072 target IS the used object's own coid (UseObjectPacket now parses the real client wire).
        // The old ResolveTargetCoid useType-fallback hack is gone — it only worked pre-v278 because local
        // objects put Global=0 in the byte the misaligned parse read as Target.Coid.
        var targetCoid = packet.Target.Coid;
        Logger.WriteLog(LogType.Debug,
            "UseObject: char={0} target={1} objectiveId={2} resolvedCoid={3}",
            character.Name,
            packet.Target,
            packet.ObjectiveId,
            targetCoid);

        if (targetCoid > 0)
        {
            // Proximity gate: measure from the same forward car-point the client uses (GetInteractMeasurePoint), so
            // the server's 15^2 check agrees with the client's "Press X to interact" prompt at every heading. One
            // uniform gate for X and mouse alike. NOTE: the logged dist is now from the car-front, not the center.
            var targetObj = character.Map.GetObjectByCoid(targetCoid);
            var measurePos = GetInteractMeasurePoint(character);
            if (targetObj != null && measurePos.DistSq(targetObj.Position) > MaxInteractDistance * MaxInteractDistance)
            {
                Logger.WriteLog(LogType.Debug,
                    "UseObject: rejected - char={0} target={1} out of range (dist={2:F1} max={3} from car-front)",
                    character.Name,
                    targetCoid,
                    System.Math.Sqrt(measurePos.DistSq(targetObj.Position)),
                    MaxInteractDistance);
                return;
            }
        }

        // "useitem" objective: pressing X on a targeted world object (e.g. mission 3035's compressor
        // 9301) completes the active use-item objective. Handle before the NPC path since the object
        // isn't an NPC. R8: pass the client's matched objective id (packet.ObjectiveId, +0x18) so a target
        // shared across multiple active missions completes the objective the client actually resolved.
        if (TryCompleteUseItemObjective(conn, character, targetCoid, packet.ObjectiveId))
            return;

        var npc = FindNpcByCoid(character.Map, targetCoid);
        if (npc == null)
        {
            Logger.WriteLog(LogType.Debug, "UseObject: no NPC for coid {0}", targetCoid);
            return;
        }

        var npcCbid = npc.CBID;
        var npcTfid = npc.ObjectId;

        conn.CancelPendingFollowUpDialog();

        var dialogMissions = BuildDialogMissions(character, npcCbid);
        if (dialogMissions.Count == 0)
        {
            Logger.WriteLog(LogType.Debug,
                "UseObject: no dialog missions for NPC cbid={0}",
                npcCbid);
            return;
        }

        if (!conn.ScheduleTutorialGrantBeforeDialog(character, npcTfid, dialogMissions, "rogers-turn-in"))
        {
            PrepareClientTurnInDialog(conn, character, npcCbid, dialogMissions);
            SendNpcMissionDialog(conn, character, npcTfid, dialogMissions);
        }
    }

    public static void HandleMissionDialogResponse(TNLConnection conn, MissionDialogResponsePacket packet)
    {
        var character = conn.CurrentCharacter;
        if (character?.Map == null)
            return;

        Logger.WriteLog(LogType.Debug,
            "MissionDialogResponse(0x206E): mission={0} accepted={1} npc={2}",
            packet.MissionId,
            packet.Accepted,
            packet.MissionGiver.Coid);

        MissionSyncLogger.Log(
            "NpcInteract: MissionDialogResponse(0x206E) mission={0} accepted={1} npc={2}",
            packet.MissionId,
            packet.Accepted,
            packet.MissionGiver.Coid);

        var npc = FindNpcByCoid(character.Map, packet.MissionGiver.Coid);
        if (npc == null && packet.MissionGiver.Coid > 0)
            npc = FindNpcByTfid(character.Map, packet.MissionGiver);

        var npcCbid = npc?.CBID ?? 0;

        // Dual-entry 0x206D (v40/v48) shows a Biomek + New Dawn picker; Accept on 714 pollutes the journal.
        if (packet.MissionId == TutorialMissionProfile.ResolveStarterTurnInObjectiveId() && packet.Accepted)
        {
            conn.ScrubRetailMission714FromClient("biomek-picker-accept");
            MissionSyncLogger.Log(
                "NpcInteract: ignoring 0x206E mission=714 accepted=True (Biomek picker, not turn-in OK)");
            return;
        }

        // Client OK (0x206E) often sends missionId=0 and only the NPC TFID (28-byte payload).
        var missionCandidates = ResolveDialogResponseMissions(character, packet.MissionId, npcCbid);
        foreach (var missionId in missionCandidates)
        {
            if (TryCompleteDeliverFromDialog(conn, character, missionId, npcCbid))
                return;
        }

        if (packet.MissionId <= 0)
        {
            Logger.WriteLog(LogType.Debug,
                "MissionDialogResponse: no mission id in packet and no deliver turn-in for npc={0}",
                npcCbid);
            return;
        }

        // Objective id 714 collides with retail mission 714 — never grant Bastions II from dialog echo.
        if (packet.MissionId == TutorialMissionProfile.ResolveStarterTurnInObjectiveId())
        {
            MissionSyncLogger.Log(
                "NpcInteract: ignoring 0x206E mission=714 (tutorial objective id, not a grantable mission)");
            return;
        }

        // Retail client sends accepted=false for both OK and Accept; missionId selects the action.
        if (!CanOfferMission(character, packet.MissionId))
        {
            Logger.WriteLog(LogType.Debug,
                "MissionDialogResponse: mission {0} not offerable for {1}",
                packet.MissionId,
                character.Name);
            return;
        }

        // R5: only grant a mission the NPC being talked to actually gives. CanOfferMission already scoped by
        // continent; this refuses a continent-valid mission whose giver is a DIFFERENT resolved NPC (so talking
        // to NPC A can't grant NPC B's mission). No-giver missions and an unresolved NPC fall through.
        var acceptGiverCbid = AssetManager.Instance.GetMission(packet.MissionId)?.NPC ?? 0;
        if (!IsMissionGrantAllowedForNpc(acceptGiverCbid, npcCbid))
        {
            MissionSyncLogger.Log(
                "MissionDialogResponse: mission {0} (giver cbid {1}) not given by npc {2} - refusing grant",
                packet.MissionId,
                acceptGiverCbid,
                npcCbid);
            return;
        }

        GrantMission(conn, character, packet.MissionId);
    }

    /// <summary>
    /// Tutorial turn-in sends mission id 554 only (single dialog, no Biomek 714 picker).
    /// </summary>
    private static IReadOnlyList<int> BuildNpcMissionDialogPacketIds(int missionId) =>
        [missionId];

    private static List<int> ResolveDialogResponseMissions(Character character, int packetMissionId, int npcCbid)
    {
        // Client echoes objective id 714 on turn-in OK (accepted=false). Only remap when the player
        // actually has a deliver turn-in here — never treat as retail mission 714 ("Bastions II").
        if (packetMissionId == TutorialMissionProfile.ResolveStarterTurnInObjectiveId())
        {
            var hasTurnIn = character.CurrentQuests.Any(q =>
                q.MissionId == TutorialMissionProfile.StarterMissionId && HasDeliverTurnIn(q, npcCbid));

            if (hasTurnIn)
                packetMissionId = TutorialMissionProfile.StarterMissionId;
            else
                return [];
        }

        if (packetMissionId > 0)
            return [packetMissionId];

        var inferred = new List<int>();
        foreach (var quest in character.CurrentQuests)
        {
            if (!HasDeliverTurnIn(quest, npcCbid))
                continue;

            if (!inferred.Contains(quest.MissionId))
                inferred.Add(quest.MissionId);
        }

        if (inferred.Count > 0)
        {
            MissionSyncLogger.Log(
                "NpcInteract: inferred mission(s) [{0}] from 0x206E npc cbid={1}",
                string.Join(',', inferred),
                npcCbid);
        }

        return inferred;
    }

    private static List<int> BuildDialogMissions(Character character, int npcCbid)
    {
        var missions = new List<int>();

        foreach (var quest in character.CurrentQuests)
        {
            if (!HasDeliverTurnIn(quest, npcCbid))
                continue;

            if (!missions.Contains(quest.MissionId))
                missions.Add(quest.MissionId);
        }

        if (missions.Count > 0)
            return missions;

        // Active missions from this NPC — opens the in-progress status dialog (not turn-in).
        foreach (var quest in character.CurrentQuests)
        {
            if (!IsMissionNpcGiver(quest.MissionId, npcCbid))
                continue;

            if (!missions.Contains(quest.MissionId))
                missions.Add(quest.MissionId);
        }

        if (missions.Count > 0)
            return missions;

        foreach (var missionId in GetOfferableMissions(character, npcCbid))
        {
            if (!missions.Contains(missionId))
                missions.Add(missionId);
        }

        return missions;
    }

    private static bool IsMissionNpcGiver(int missionId, int npcCbid)
    {
        var mission = AssetManager.Instance.GetMission(missionId);
        return mission != null && mission.NPC == npcCbid;
    }

    /// <summary>
    /// R5 accept guard: a client may only accept a mission from the NPC that actually GIVES it. This runs in
    /// addition to the continent guard in <see cref="CanOfferMission"/> (which is load-bearing — 21 giver CBIDs
    /// are reused across continents). Returns true (grant allowed) when the mission has no specific giver
    /// (<paramref name="missionGiverCbid"/> &lt;= 0, e.g. auto-granted tutorial missions) or the NPC could not be
    /// resolved (<paramref name="talkingToCbid"/> &lt;= 0 — the continent guard alone then governs); otherwise the
    /// giver must equal the NPC being talked to. NOTE: region-level scoping is NOT possible — region is not tracked
    /// at runtime (SectorMap sends RegionId = -1), so npc+continent is the tightest feasible bind.
    /// </summary>
    internal static bool IsMissionGrantAllowedForNpc(int missionGiverCbid, int talkingToCbid)
        => talkingToCbid <= 0 || missionGiverCbid <= 0 || missionGiverCbid == talkingToCbid;

    /// <summary>
    /// Credits an active Kill objective when the player destroys a matching object (matched by CBID),
    /// advancing/completing the objective via the standard objective-state path.
    /// Returns true if a kill was credited — the caller should then destroy the object.
    ///
    /// This doubles as the damage gate for otherwise-indestructible mission targets (e.g. the
    /// "Destroy the condenser" GraphicsObject): if the attacker has no active Kill objective whose
    /// TargetCBID matches the object, this returns false and the object is left untouched. That keeps
    /// non-objective objects — and the SAME object during an earlier phase (e.g. the teal "shut down"
    /// step, whose active objective is a UseItem, not a Kill) — safe from accidental destruction/softlock.
    /// </summary>
    /// <summary>
    /// Side-effect-free check: does this target's CBID match an active Kill/destroy objective for the
    /// character? Used by server cone acquisition to include mission-destroyable world objects (which
    /// often have no real HP) without crediting — the actual credit+destroy happens on hit via
    /// <see cref="TryCreditKillObjectiveTarget"/>. Scenery with no matching objective returns false.
    /// </summary>
    public static bool IsKillObjectiveTarget(Character character, ClonedObjectBase target)
    {
        if (character == null || target == null || target.CBID <= 0)
            return false;

        foreach (var quest in character.CurrentQuests.ToList())
        {
            var mission = AssetManager.Instance.GetMission(quest.MissionId);
            if (mission == null)
                continue;

            if (!mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
                continue;

            if (objective.Requirements.OfType<ObjectiveRequirementKill>()
                .Any(k => k.TargetCBID > 0 && k.TargetCBID == target.CBID))
                return true;
        }

        return false;
    }

    public static bool TryCreditKillObjectiveTarget(TNLConnection conn, Character character, ClonedObjectBase target)
    {
        if (conn == null || character == null || target == null)
            return false;

        var targetCbid = target.CBID;
        if (targetCbid <= 0)
            return false;

        foreach (var quest in character.CurrentQuests.ToList())
        {
            var mission = AssetManager.Instance.GetMission(quest.MissionId);
            if (mission == null)
                continue;

            var seq = quest.ActiveObjectiveSequence;
            if (!mission.Objectives.TryGetValue(seq, out var objective))
                continue;

            // A TargetIsTemplateVehicle kill (e.g. Final Exam 5422 kills template #580) keys on the vehicle's
            // TEMPLATE index (stamped at Vehicle.TemplateId / client vehicle+0x14c), NOT its chassis CBID. Only a
            // template-spawned vehicle has TemplateId > 0, so this can't false-match a normal target.
            var templateId = (target as Vehicle)?.TemplateId ?? -1;

            ObjectiveRequirementKill kill = null;
            foreach (var k in objective.Requirements.OfType<ObjectiveRequirementKill>())
            {
                if (k.TargetCBID > 0 && (k.TargetCBID == targetCbid || (templateId > 0 && k.TargetCBID == templateId)))
                {
                    kill = k;
                    break;
                }

                // Diagnostic: an active Kill objective whose CBID doesn't match what was shot.
                // Reveals whether the mission's TargetCBID equals the object's CBID (e.g. condenser 7431).
                Logger.WriteLog(LogType.Debug,
                    "NpcInteract: kill-objective near-miss mission={0} seq={1} TargetCBID={2} vs shot cbid={3}",
                    quest.MissionId, seq, k.TargetCBID, targetCbid);
            }
            if (kill == null)
                continue;

            if (seq < 0 || seq >= quest.ObjectiveProgress.Length)
                continue;

            var required = kill.NumToKill > 0 ? kill.NumToKill : Math.Max(1, quest.ObjectiveMax[seq]);
            quest.ObjectiveProgress[seq] = Math.Min(required, quest.ObjectiveProgress[seq] + 1);

            Logger.WriteLog(LogType.Debug,
                "NpcInteract: kill-credit mission={0} seq={1} targetCbid={2} progress={3}/{4}",
                quest.MissionId, seq, targetCbid, quest.ObjectiveProgress[seq], required);

            // Update kill progress on the client: write the slot float AND set the requirement's bitmask
            // bit so Net_HandleObjectiveState_0x2071 (@0x809460) refreshes the journal/done-check for it.
            // (RE: the 0x2071 handler only calls a requirement's UI/done vtbl+0x20 for bits set in the
            // bitmask. v89 used bitmask 0 -> slot written but never refreshed; and a follow-up legacy
            // SendObjectiveState wrote its int fields over the slot floats -> stuck at 0/N. Use slot
            // progress WITH the requirement bit, and finish via 0x2070 like patrol — no legacy update.)
            if (kill.FirstStateSlot < ObjectiveStatePacket.SlotCount)
            {
                var reqBit = objective.Requirements.IndexOf(kill);
                if (reqBit < 0)
                    reqBit = 0;

                var progressPacket = new ObjectiveStatePacket
                {
                    ObjectiveBitmask = 1u << reqBit,
                    MissionId = objective.ObjectiveId,
                    UseSlotProgress = true,
                };
                progressPacket.SlotProgress[kill.FirstStateSlot] = quest.ObjectiveProgress[seq];
                conn.SendGamePacket(progressPacket);
            }

            if (quest.ObjectiveProgress[seq] < required)
                return true; // more kills needed; progress shown, objective stays active

            // Objective satisfied -> finish it on the client via 0x2070 CompleteDynamicObjective (same as
            // the patrol/useitem advance), then advance the sequence, or complete the mission if last.
            var hasNext = mission.Objectives.Values.Any(o => o.Sequence > seq);
            if (hasNext)
            {
                conn.SendGamePacket(new CompleteDynamicObjectivePacket
                {
                    MissionId = quest.MissionId,
                    ObjectiveId = objective.ObjectiveId,
                });
                quest.ActiveObjectiveSequence = mission.Objectives.Values
                    .Where(o => o.Sequence > seq)
                    .Min(o => o.Sequence);
                return true;
            }

            // v301: last objective. If it's an NPC turn-in (ReturnToNPC==-1, e.g. Wrecking Machine "kill the
            // facility, report back to Helena") do NOT auto-complete on the kill — leave the quest active
            // (progress shown above) so talking to the turn-in NPC opens the completion dialog + reward picker.
            CompleteMissionOrAwaitTurnIn(conn, character, quest, objective);
            return true;
        }

        return false;
    }

    private static bool HasDeliverTurnIn(CharacterQuest quest, int npcCbid)
    {
        var mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission == null)
            return false;

        if (!mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
            return false;

        foreach (var req in objective.Requirements)
        {
            if (req is not ObjectiveRequirementDeliver deliver)
                continue;

            if (!deliver.NPCTargetCompletes || deliver.NPCTargetCBID != npcCbid)
                continue;

            if (deliver.RequireItemToComplete && deliver.ItemCBID > 0)
                continue;

            return true;
        }

        // v301: giver turn-in — a final objective with ReturnToNPC==-1 and NO explicit Deliver requirement
        // (e.g. Wrecking Machine 2968: kill the facility, report back to the giver Instructor Helena) turns in
        // at the mission GIVER once its field task is satisfied. See data/re_reports/abrupt_completion_bug_report.md.
        if (objective.ReturnToNPC == -1 && mission.NPC > 0 && mission.NPC == npcCbid
            && IsObjectiveFieldSatisfied(quest))
        {
            return true;
        }

        return false;
    }

    /// <summary>The active objective's field task (kill/patrol/use progress) has reached its required count.</summary>
    private static bool IsObjectiveFieldSatisfied(CharacterQuest quest)
    {
        var seq = quest.ActiveObjectiveSequence;
        var required = seq < quest.ObjectiveMax.Length ? Math.Max(1, quest.ObjectiveMax[seq]) : 1;
        return seq < quest.ObjectiveProgress.Length && quest.ObjectiveProgress[seq] >= required;
    }

    /// <summary>True if <paramref name="objective"/> is fully satisfied by delivering to <paramref name="npcCbid"/>
    /// right now — every requirement is a Deliver to THIS npc (or a target-less TakeItemAtEnd bookkeeping step).
    /// Used to chain a delivery hand-off to completion in one turn-in (3979 seq0->seq2) rather than advancing to
    /// a client-invisible objective. Any non-deliver requirement, or a deliver to a DIFFERENT explicit npc, makes
    /// it non-chainable (it needs other work / another location) — see objective-advance-client-cannot-add.</summary>
    private static bool IsDeliveryHandoffStep(MissionObjective objective, int npcCbid)
    {
        if (objective == null || objective.Requirements.Count == 0)
            return false;

        var hasDeliverHere = false;
        foreach (var req in objective.Requirements)
        {
            if (req is ObjectiveRequirementDeliver d)
            {
                if (d.NPCTargetCBID > 0 && d.NPCTargetCBID != npcCbid)
                    return false; // a delivery to a different NPC = a separate hand-off elsewhere
                hasDeliverHere = true;
            }
            else
            {
                return false; // kill / patrol / go-to etc. -> genuine next step, do not chain
            }
        }

        return hasDeliverHere;
    }

    /// <summary>v301: a mission whose completing objective is an NPC turn-in (MissionObjective.ReturnToNPC == -1,
    /// e.g. Final Exam "Meet Gunny", Wrecking Machine "report back") must NOT auto-complete on the world event
    /// (patrol proximity / final kill / use-item). The field task is satisfied, but the mission completes only
    /// when the player TALKS to the turn-in NPC — which opens the completion dialog + reward picker + grants the
    /// rewards (retail has NO proximity completion for a deliver/return objective). ReturnToNPC==0 = genuine
    /// in-world auto-complete (unchanged). See data/re_reports/abrupt_completion_bug_report.md.</summary>
    private static bool RequiresNpcTurnIn(MissionObjective objective) => objective.ReturnToNPC == -1;

    /// <summary>Complete the mission in-world, OR (if the completing objective is an NPC turn-in) leave it active
    /// awaiting the talk-to-NPC dialog turn-in. Returns true if the mission was completed here.</summary>
    private static bool CompleteMissionOrAwaitTurnIn(
        TNLConnection conn, Character character, CharacterQuest quest, MissionObjective objective)
    {
        if (RequiresNpcTurnIn(objective))
        {
            MissionSyncLogger.Log(
                "NpcInteract: mission={0} seq={1} field task done -> AWAITING NPC turn-in (ReturnToNPC=-1)",
                quest.MissionId,
                quest.ActiveObjectiveSequence);
            return false;
        }

        quest.State = 1;
        character.CompletedMissionIds.Add(quest.MissionId);
        SendMissionCompletion(conn, character, quest);
        character.CurrentQuests.Remove(quest);
        return true;
    }

    private static bool TryCompleteDeliverFromDialog(
        TNLConnection conn,
        Character character,
        int missionId,
        int npcCbid)
    {
        var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == missionId);
        if (quest == null || !HasDeliverTurnIn(quest, npcCbid))
            return false;

        var mission = AssetManager.Instance.GetMission(missionId);
        if (mission == null)
            return false;

        if (!mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
            return false;

        ObjectiveRequirementDeliver deliver = null;
        foreach (var req in objective.Requirements)
        {
            if (req is ObjectiveRequirementDeliver d && d.NPCTargetCompletes && d.NPCTargetCBID == npcCbid)
            {
                deliver = d;
                break;
            }
        }

        var seq = quest.ActiveObjectiveSequence;
        if (deliver != null)
        {
            var required = deliver.NumToDeliver > 0 ? deliver.NumToDeliver : quest.ObjectiveMax[seq];
            quest.ObjectiveProgress[seq] = required;
        }
        else if (!(objective.ReturnToNPC == -1 && mission.NPC == npcCbid && IsObjectiveFieldSatisfied(quest)))
        {
            // v301: no explicit Deliver requirement AND not a satisfied giver turn-in -> not completable here.
            // (The giver case — e.g. Wrecking Machine kill-then-report — falls through to completion below with
            // its field task already satisfied by the kill; HasDeliverTurnIn above already gated it.)
            return false;
        }

        Logger.WriteLog(LogType.Debug,
            "NpcInteract: dialog turn-in mission={0} seq={1} npc={2}",
            missionId,
            seq,
            npcCbid);

        // v306: if this delivery objective takes the quest item at end (3979 seq2 -> GPS Unit), consume it.
        ConsumeQuestDeliverItems(conn, character, quest, objective);

        // The client cannot activate a not-yet-present objective in place: inbound 0x2071 only UPDATES
        // objective records already in char+0x55c, and there is no client-local advance (RE 2026-07-13,
        // memory objective-advance-client-cannot-add). So a server advance to a later sequence strands the
        // client on the current objective (mission 3979 Kid-Gareth "wrong in-progress text"). For a delivery
        // hand-off — 3979 seq0 "Deliver GPS to Gareth" -> seq2 "Deliver GPS to Gareth" (TakeItemAtEnd) — every
        // remaining objective is satisfied by THIS same-NPC delivery = one logical turn-in, so chain through
        // them and complete now (keyed on the still-client-visible objId) instead of advancing into the void.
        var remaining = mission.Objectives.Values
            .Where(o => o.Sequence > seq)
            .OrderBy(o => o.Sequence)
            .ToList();

        if (remaining.Count > 0 && remaining.All(o => IsDeliveryHandoffStep(o, npcCbid)))
        {
            foreach (var later in remaining)
                ConsumeQuestDeliverItems(conn, character, quest, later); // 3979 seq2 -> remove GPS Unit
            // fall through to completion below WITHOUT advancing ActiveObjectiveSequence (stays client-visible)
        }
        else if (remaining.Count > 0)
        {
            // Genuine multi-step (a non-delivery next objective, e.g. kill/patrol). Advance via 0x2070
            // CompleteDynamicObjective on the CURRENT objective — the REAL in-place advance. The client
            // handler (CompleteObjective @0x00533f90 -> AddNewObjective @0x00531b00) completes it AND inserts
            // the next objective into BOTH char+0x548 and char+0x55c. 0x2071 State=New could not do this (it
            // only updates an already-present record — see objective-advance-client-cannot-add), which is why
            // the old code stranded the client. Mirrors the kill-credit advance path, which already uses 0x2070.
            conn.SendGamePacket(new CompleteDynamicObjectivePacket
            {
                MissionId = quest.MissionId,
                ObjectiveId = objective.ObjectiveId,
            });
            quest.ActiveObjectiveSequence = remaining[0].Sequence;
            MissionPersistence.Instance.OnQuestChanged(character, quest); // persist mid-mission advance
            return true;
        }

        quest.State = 1;
        character.CompletedMissionIds.Add(missionId);
        SendMissionCompletion(conn, character, quest);
        character.CurrentQuests.Remove(quest);
        conn.PatrolSatisfiedTurnIns.RemoveWhere(k => k.mission == missionId); // v302: allow re-satisfy on re-accept

        if (missionId == TutorialMissionProfile.StarterMissionId)
            character.TutorialGiveMissionDispatched = true;

        var followUps = GetFollowUpOffers(character, npcCbid, missionId);
        if (followUps.Count > 0 && npcCbid > 0)
        {
            var npc = FindNpcByCbid(character.Map, npcCbid);
            if (npc != null)
                conn.ScheduleFollowUpMissionDialog(npc.ObjectId, followUps);
        }

        return true;
    }

    /// <summary>
    /// Client opcode 0x20B3 (AutoPatrol): the client reports it reached the active patrol objective's
    /// waypoint (sent every tick while within AutoCompleteDistance of the GenericTarget). The server
    /// verifies proximity to that target and, if reached, advances the patrol objective to the next
    /// waypoint (or completes the mission after the last). Sending the new objective state retargets
    /// the client's waypoint arrow and stops the resend. No payload parse needed (server-authoritative
    /// proximity check; framing is per-packet).
    /// </summary>
    internal static void HandleAutoPatrol(TNLConnection conn)
    {
        var character = conn.CurrentCharacter;
        var vehicle = character?.CurrentVehicle;
        if (vehicle == null || character.Map == null)
            return;

        foreach (var quest in character.CurrentQuests.ToList())
        {
            if (character.CompletedMissionIds.Contains(quest.MissionId))
                continue;

            var mission = AssetManager.Instance.GetMission(quest.MissionId);
            if (mission == null
                || !mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
            {
                continue;
            }

            var patrol = objective.Requirements.OfType<ObjectiveRequirementPatrol>().FirstOrDefault();
            if (patrol == null || !patrol.AutoComplete)
                continue;

            var targetCoid = patrol.GenericTargets.FirstOrDefault(t => t > 0);
            if (targetCoid <= 0 || !TryGetMapObjectPosition(character.Map, targetCoid, out var targetPos))
                continue;

            var radius = patrol.AutoCompleteDistance > 0 ? patrol.AutoCompleteDistance : 25f;
            if (vehicle.Position.DistSq(targetPos) > radius * radius)
                continue;

            var seq = quest.ActiveObjectiveSequence;
            var hasNext = mission.Objectives.Values.Any(o => o.Sequence > seq);

            // v302: a FINAL turn-in objective (ReturnToNPC==-1) with a patrol sub-requirement — Final Exam seq1
            // is "Follow waypoints" [Patrol] + "Speak with Gunny" [Deliver]. Reaching the waypoint SATISFIES the
            // patrol requirement but must NOT complete the mission: the Deliver (talk to Gunny) is the real
            // turn-in. Mark the patrol slot done ONCE (per-requirement 0x2071, mirrors the kill-progress path) so
            // the client's "Follow waypoints" checks off AND its IsMissionComplete @0x52b420 passes when the
            // player talks to Gunny => the completion panel + reward picker (v300) open. Then leave the objective
            // active. (v301 mistakenly SKIPPED the patrol entirely, so it never satisfied client-side and the
            // turn-in showed the red in-progress text instead of the panel.)
            if (!hasNext && RequiresNpcTurnIn(objective))
            {
                if (conn.PatrolSatisfiedTurnIns.Add((quest.MissionId, seq)))
                {
                    var reqBit = objective.Requirements.IndexOf(patrol);
                    if (reqBit < 0)
                        reqBit = 0;

                    var patrolDone = new ObjectiveStatePacket
                    {
                        ObjectiveBitmask = 1u << reqBit,
                        MissionId = objective.ObjectiveId,
                        UseSlotProgress = true,
                    };
                    if (patrol.FirstStateSlot < ObjectiveStatePacket.SlotCount)
                        patrolDone.SlotProgress[patrol.FirstStateSlot] = 1f;
                    conn.SendGamePacket(patrolDone);

                    MissionSyncLogger.Log(
                        "AutoPatrol: mission={0} seq={1} patrol waypoint reached -> requirement satisfied, AWAITING NPC turn-in",
                        quest.MissionId,
                        seq);
                }

                continue;
            }

            MissionSyncLogger.Log(
                "AutoPatrol: mission={0} seq={1} objId={2} target={3} reached -> {4} (0x2070)",
                quest.MissionId,
                seq,
                objective.ObjectiveId,
                targetCoid,
                hasNext ? "advance" : "complete");

            if (hasNext)
            {
                // Finish this sub-objective on the client (0x2070 CompleteDynamicObjective): the client
                // advances its active objective and retargets the waypoint arrow to the next target
                // (verified in Net_HandleCompleteDynamicObjective_0x2070 @0x80ff00). The server advances
                // its own sequence so the next AutoPatrol proximity-checks the correct target.
                conn.SendGamePacket(new CompleteDynamicObjectivePacket
                {
                    MissionId = quest.MissionId,
                    ObjectiveId = objective.ObjectiveId,
                });
                quest.ActiveObjectiveSequence = mission.Objectives.Values
                    .Where(o => o.Sequence > seq)
                    .Min(o => o.Sequence);
            }
            else
            {
                // Last objective: SendMissionCompletion sends the 0x2070 finish + rewards.
                quest.State = 1;
                character.CompletedMissionIds.Add(quest.MissionId);
                SendMissionCompletion(conn, character, quest);
                character.CurrentQuests.Remove(quest);
            }

            return;
        }
    }

    /// <summary>
    /// "useitem" objective (interact with a targeted world object): when the player presses X on the
    /// object that matches the active objective's PrimaryCOID/PrimaryCBID, advance it (same 0x2070
    /// advance as patrol) or complete the mission if it was the last objective. Returns true if this
    /// UseObject was consumed by a use-item objective.
    ///
    /// If the requirement has ProgressTime > 0, this starts a server-tracked channel (opcode 0x20AF)
    /// instead of completing immediately - see <see cref="TryTickChanneling"/> for the completion path.
    /// </summary>
    private static bool TryCompleteUseItemObjective(
        TNLConnection conn, Character character, long targetCoid, int clientObjectiveId)
    {
        var quests = character.CurrentQuests.ToList();

        // R8: the client tells us WHICH active objective it matched for this use (UseObjectPacket.ObjectiveId,
        // wire +0x18). When it is a real id (>0), prefer the quest whose active objective id equals it, so a
        // target shared by use-item objectives across multiple active missions completes the objective the
        // player's client actually resolved — not merely the first quest we happen to scan. A missing/none
        // client id (-1/0) or one that resolves to nothing falls back to the original first-match scan, so this
        // is strictly additive (no behavior change on single-objective targets like the tutorial compressor).
        if (clientObjectiveId > 0)
        {
            foreach (var quest in quests)
            {
                if (TryResolveActiveUseItem(character, quest, targetCoid, out var mission, out var objective, out var useItem)
                    && objective.ObjectiveId == clientObjectiveId)
                {
                    return ConsumeUseItemObjective(conn, character, quest, mission, objective, useItem, targetCoid);
                }
            }
        }

        foreach (var quest in quests)
        {
            if (TryResolveActiveUseItem(character, quest, targetCoid, out var mission, out var objective, out var useItem))
                return ConsumeUseItemObjective(conn, character, quest, mission, objective, useItem, targetCoid);
        }

        return false;
    }

    /// <summary>
    /// True if <paramref name="quest"/>'s ACTIVE objective is a UseItem requirement whose target matches
    /// <paramref name="targetCoid"/> (by PrimaryItem coid or PrimaryCBID on the map object). Skips completed
    /// missions. Outputs the resolved mission/objective/useItem for the caller to consume.
    /// </summary>
    private static bool TryResolveActiveUseItem(
        Character character,
        CharacterQuest quest,
        long targetCoid,
        out Mission mission,
        out MissionObjective objective,
        out ObjectiveRequirementUseItem useItem)
    {
        mission = null;
        objective = null;
        useItem = null;

        if (character.CompletedMissionIds.Contains(quest.MissionId))
            return false;

        mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission == null || !mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out objective))
            return false;

        useItem = objective.Requirements.OfType<ObjectiveRequirementUseItem>().FirstOrDefault();
        if (useItem == null)
            return false;

        return (useItem.PrimaryItem > 0 && useItem.PrimaryItem == targetCoid)
            || (useItem.PrimaryCBID > 0 && MapObjectHasCbid(character.Map, targetCoid, useItem.PrimaryCBID));
    }

    /// <summary>
    /// Consume a matched UseItem objective for a quest: start a server-tracked channel (ProgressTime &gt; 0, see
    /// <see cref="TryTickChanneling"/>) or advance/complete immediately. Always returns true (the use was consumed).
    /// </summary>
    private static bool ConsumeUseItemObjective(
        TNLConnection conn,
        Character character,
        CharacterQuest quest,
        Mission mission,
        MissionObjective objective,
        ObjectiveRequirementUseItem useItem,
        long targetCoid)
    {
        if (useItem.ProgressTime > 0 && !character.IsChanneling)
        {
            var reqIndex = objective.Requirements.IndexOf(useItem);
            var startPos = character.CurrentVehicle?.Position ?? character.Position;
            character.StartChanneling(quest.MissionId, quest.ActiveObjectiveSequence, useItem.ProgressTime, startPos);

            conn.SendGamePacket(new ProgressBarPacket
            {
                Show = true,
                ObjectiveCbid = objective.ObjectiveId,
                RequirementIndex = (byte)Math.Max(0, reqIndex),
            });

            MissionSyncLogger.Log(
                "UseItem: mission={0} seq={1} objId={2} started channel duration={3}s",
                quest.MissionId,
                quest.ActiveObjectiveSequence,
                objective.ObjectiveId,
                useItem.ProgressTime);

            return true;
        }

        AdvanceOrCompleteUseItemObjective(conn, character, quest, mission, objective, targetCoid);
        return true;
    }

    /// <summary>
    /// Completes the shared "advance to next objective, or finish the mission" logic used by both the
    /// immediate (ProgressTime == 0) and channeled (ProgressTime > 0, see <see cref="TryTickChanneling"/>)
    /// UseItem paths.
    /// </summary>
    private static void AdvanceOrCompleteUseItemObjective(
        TNLConnection conn,
        Character character,
        CharacterQuest quest,
        Mission mission,
        MissionObjective objective,
        long targetCoid)
    {
        var seq = quest.ActiveObjectiveSequence;
        var hasNext = mission.Objectives.Values.Any(o => o.Sequence > seq);
        MissionSyncLogger.Log(
            "UseItem: mission={0} seq={1} objId={2} used object {3} -> {4}",
            quest.MissionId,
            seq,
            objective.ObjectiveId,
            targetCoid,
            hasNext ? "advance" : "complete");

        if (hasNext)
        {
            conn.SendGamePacket(new CompleteDynamicObjectivePacket
            {
                MissionId = quest.MissionId,
                ObjectiveId = objective.ObjectiveId,
            });
            quest.ActiveObjectiveSequence = mission.Objectives.Values
                .Where(o => o.Sequence > seq)
                .Min(o => o.Sequence);
        }
        else
        {
            // v301: a final use-item objective that turns in at an NPC (ReturnToNPC==-1) awaits the talk-to-NPC
            // dialog turn-in instead of auto-completing on the use. Otherwise complete in-world as before.
            CompleteMissionOrAwaitTurnIn(conn, character, quest, objective);
        }
    }

    // Channeling is interrupted if the character moves more than this far from where it started
    // (RE: client cancels on player movement per Gemini's report; exact client-side threshold not
    // independently verified this session, 0.3 units is a conservative starting value).
    private const float ChannelingMoveCancelDistance = 0.3f;

    /// <summary>
    /// Per-connection channeling tick, called from TNLConnection.PrepareWritePacket (same idiom as the
    /// other TryXxx pending-state checks there). Cancels the active channel if the character moved too
    /// far from the start position, otherwise completes the use-item objective once the duration elapses.
    /// </summary>
    internal static void TryTickChanneling(TNLConnection conn)
    {
        var character = conn.CurrentCharacter;
        if (character == null || !character.IsChanneling)
            return;

        var vehicle = character.CurrentVehicle;
        var currentPos = vehicle?.Position ?? character.Position;
        if (currentPos.DistSq(character.ChannelingStartPosition) > ChannelingMoveCancelDistance * ChannelingMoveCancelDistance)
        {
            CancelChanneling(conn, character, "moved");
            return;
        }

        if (Environment.TickCount64 < character.ChannelingEndDueMs)
            return;

        var missionId = character.ChannelingMissionId;
        var seq = character.ChannelingSequence;
        character.CancelChanneling();

        var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == missionId);
        var mission = AssetManager.Instance.GetMission(missionId);
        if (quest == null || mission == null || quest.ActiveObjectiveSequence != seq
            || !mission.Objectives.TryGetValue(seq, out var objective))
        {
            // Mission/objective state changed out from under the channel (e.g. abandoned, or advanced
            // some other way) - nothing to complete.
            return;
        }

        AdvanceOrCompleteUseItemObjective(conn, character, quest, mission, objective, targetCoid: -1);
    }

    /// <summary>Cancels an in-progress channel: sends SubAction=0 (client shows the interrupt text and
    /// hides the bar) and clears server-side channeling state.</summary>
    private static void CancelChanneling(TNLConnection conn, Character character, string reason)
    {
        character.CancelChanneling();
        conn.SendGamePacket(new ProgressBarPacket { Show = false });
        Logger.WriteLog(LogType.Debug, "Channeling cancelled for {0}: {1}", character.Name, reason);
    }

    private static bool MapObjectHasCbid(SectorMap map, long coid, int cbid)
    {
        var obj = map.GetObjectByCoid(coid);
        return obj != null && obj.CBID == cbid;
    }

    private static bool TryGetMapObjectPosition(SectorMap map, long coid, out Vector3 position)
    {
        var tfid = new TFID(coid, false);
        if (map.Triggers.TryGetValue(tfid, out var trigger))
        {
            position = trigger.Position;
            return true;
        }

        if (map.Objects.TryGetValue(tfid, out var obj))
        {
            position = obj.Position;
            return true;
        }

        position = default;
        return false;
    }

    private static void GrantMission(TNLConnection conn, Character character, int missionId)
    {
        if (character.CurrentQuests.Any(q => q.MissionId == missionId))
            return;

        var quest = new CharacterQuest(missionId, 0);
        quest.PopulateFromAssets();
        character.CurrentQuests.Add(quest);
        MissionPersistence.Instance.OnQuestChanged(character, quest); // persist the accepted mission

        Logger.WriteLog(LogType.Debug,
            "NpcInteract: granted mission {0} to {1} via dialog",
            missionId,
            character.Name);

        // 0x2071 New triggers CVOGJournal_RefreshUI (requires client+0xE98 — map 707 stage3 sets UsingVehicle=false).
        SendObjectiveState(conn, character, quest, MissionObjectiveState.New);

        // v306: grant any GiveItemOnStart quest item (e.g. mission 3979 -> GPS Unit into the Mission tab).
        GrantQuestDeliverItems(conn, character, quest);

        MissionSyncLogger.Log(
            "NpcInteract: granted mission {0} after MissionDialogResponse",
            missionId);

        // Prereq journal entry should already be cleared by 0x2070 at turn-in (CVOGMission_Finish).
    }

    /// <summary>v306: grant the mission/quest items for the quest's ACTIVE objective's Deliver requirements that
    /// have GiveItemOnStart=True (e.g. 3979 seq0 -> GPS Unit CBID 20045 -> Mission tab). Tracks the granted coids
    /// on the quest for TakeItemAtEnd removal. reGrant=true first DestroyObjects any previously-tracked coids
    /// (map re-entry: the client rebuilt its inventory, so re-grant fresh + drop stale ghosts). The client files
    /// the item under the Mission tab by its clonebase class (def+0x38==4) — no server flag needed. Report:
    /// data/re_reports/mission_inventory_re_report.md.</summary>
    internal static void GrantQuestDeliverItems(TNLConnection conn, Character character, CharacterQuest quest, bool reGrant = false)
    {
        var mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission == null
            || !mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
        {
            return;
        }

        var giveItems = objective.Requirements
            .OfType<ObjectiveRequirementDeliver>()
            .Where(d => d.GiveItemOnStart && d.ItemCBID > 0)
            .ToList();
        if (giveItems.Count == 0)
            return;

        if (reGrant && quest.GrantedItemCoids.Count > 0)
        {
            foreach (var coid in quest.GrantedItemCoids)
                conn.SendGamePacket(new DestroyObjectPacket(new TFID(coid, true)));
            quest.GrantedItemCoids.Clear();
        }
        else if (quest.GrantedItemCoids.Count > 0)
        {
            return; // already granted this session; don't duplicate
        }

        foreach (var deliver in giveItems)
        {
            var count = Math.Max(1, deliver.NumToDeliver);
            for (var i = 0; i < count; i++)
            {
                var coid = LootManager.Instance.GrantMissionItem(deliver.ItemCBID, character);
                if (coid > 0)
                    quest.GrantedItemCoids.Add(coid);
            }
            MissionSyncLogger.Log(
                "NpcInteract: quest {0} GiveItemOnStart granted cbid={1} x{2} reGrant={3}",
                quest.MissionId,
                deliver.ItemCBID,
                count,
                reGrant);
        }
    }

    /// <summary>v306: on a completing objective with a Deliver requirement flagged TakeItemAtEnd, consume the
    /// quest's granted items (e.g. 3979 seq2 removes the GPS Unit). The client self-removes locally; the server
    /// sends DestroyObject for the tracked coids to stay in sync + untracks them.</summary>
    internal static void ConsumeQuestDeliverItems(TNLConnection conn, Character character, CharacterQuest quest, MissionObjective objective)
    {
        if (objective == null || quest.GrantedItemCoids.Count == 0)
            return;

        var takesItem = objective.Requirements
            .OfType<ObjectiveRequirementDeliver>()
            .Any(d => d.TakeItemAtEnd);
        if (!takesItem)
            return;

        foreach (var coid in quest.GrantedItemCoids)
            conn.SendGamePacket(new DestroyObjectPacket(new TFID(coid, true)));

        MissionSyncLogger.Log(
            "NpcInteract: quest {0} TakeItemAtEnd consumed {1} item(s)",
            quest.MissionId,
            quest.GrantedItemCoids.Count);
        quest.GrantedItemCoids.Clear();
    }

    private static List<int> GetFollowUpOffers(Character character, int npcCbid, int completedMissionId)
    {
        var offers = GetOfferableMissions(character, npcCbid);

        if (TutorialMissionProfile.FollowUpChain.TryGetValue(completedMissionId, out var followUp)
            && !character.CurrentQuests.Any(q => q.MissionId == followUp)
            && !character.CompletedMissionIds.Contains(followUp)
            && !offers.Contains(followUp))
        {
            var mission = AssetManager.Instance.GetMission(followUp);
            if (mission != null && (mission.NPC <= 0 || mission.NPC == npcCbid))
                offers.Insert(0, followUp);
        }

        return offers;
    }

    private static List<int> GetOfferableMissions(Character character, int npcCbid)
    {
        EnsureMissionIndex();
        var result = new List<int>();

        if (!_missionsByNpc.TryGetValue(npcCbid, out var missionIds))
            return result;

        foreach (var missionId in missionIds)
        {
            if (CanOfferMission(character, missionId))
                result.Add(missionId);
        }

        return result;
    }

    private static bool CanOfferMission(Character character, int missionId)
    {
        var mission = AssetManager.Instance.GetMission(missionId);
        if (mission == null)
            return false;

        if (character.CompletedMissionIds.Contains(missionId) && mission.IsRepeatable == 0)
            return false;

        if (character.CurrentQuests.Any(q => q.MissionId == missionId))
            return false;

        if (mission.ReqLevelMin > 0 && character.Level < mission.ReqLevelMin)
            return false;

        if (mission.ReqLevelMax > 0 && character.Level > mission.ReqLevelMax)
            return false;

        if (mission.Continent > 0 && character.Map?.ContinentId != mission.Continent)
            return false;

        foreach (var reqId in mission.ReqMissionId)
        {
            if (reqId <= 0)
                continue;

            if (!character.CompletedMissionIds.Contains(reqId))
                return false;
        }

        if (TutorialMissionProfile.ImplicitPrereqs.TryGetValue(missionId, out var implicitReq)
            && !character.CompletedMissionIds.Contains(implicitReq))
        {
            return false;
        }

        return true;
    }

    private static void EnsureMissionIndex()
    {
        if (_missionsByNpc != null)
            return;

        lock (IndexLock)
        {
            if (_missionsByNpc != null)
                return;

            _missionsByNpc = new Dictionary<int, List<int>>();
            foreach (var mission in AssetManager.Instance.GetAllMissions())
            {
                if (mission.NPC <= 0)
                    continue;

                if (!_missionsByNpc.TryGetValue(mission.NPC, out var list))
                {
                    list = new List<int>();
                    _missionsByNpc[mission.NPC] = list;
                }

                list.Add(mission.Id);
            }
        }
    }

    private static void PrepareClientTurnInDialog(
        TNLConnection conn,
        Character character,
        int npcCbid,
        IReadOnlyList<int> dialogMissions)
    {
        foreach (var missionId in dialogMissions)
        {
            var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == missionId);
            if (quest == null || !HasDeliverTurnIn(quest, npcCbid))
                continue;

            var seq = quest.ActiveObjectiveSequence;
            var mission = AssetManager.Instance.GetMission(missionId);
            if (mission == null || !mission.Objectives.TryGetValue(seq, out var objective))
                continue;

            var deliver = objective.Requirements
                .OfType<ObjectiveRequirementDeliver>()
                .FirstOrDefault(d => d.NPCTargetCompletes && d.NPCTargetCBID == npcCbid);
            if (deliver == null)
                continue;

            // Drive the deliver requirement's per-slot progress float > 0 so the client's done-check
            // (deliver vtbl+0x8 @0x610CF0: MOVSS record + FirstStateSlot*4 + 4, COMISS 0.0, JBE fail)
            // passes -> CVOGMission_HasCompletionNode(missionId) returns true -> the dialog renders the
            // CompleteText with a "Complete" button instead of a blank give-mode frame. The four dwords
            // after the objective id in 0x2071 are per-slot floats (record+4/+8/+0xc/+0x10), keyed by
            // the objective id; bitmask 0 = pure direct write (no condition re-evaluation that could
            // recompute the slot from a zero delivered-count for NumToDeliver=0 turn-ins).
            var completePacket = new ObjectiveStatePacket
            {
                ObjectiveBitmask = 0u,
                MissionId = objective.ObjectiveId,
                UseSlotProgress = true,
            };

            // v303 SLOT-STOMP FIX: the client's 0x2071 handler (@0x809460) overwrites ALL FOUR record slots
            // from the packet on EVERY message (no merge). An objective's requirements share ONE state record
            // (keyed by objId) on DISTINCT slots, so a deliver-ONLY packet ZEROES any sibling slot the player
            // already satisfied — Final Exam 3037 seq1's Patrol slot (set at the waypoint by HandleAutoPatrol)
            // got wiped back to 0, so Patrol::IsCompleted @0x60e0f0 read 0 -> IsObjectiveReadyToComplete
            // @0x52a020 failed -> the red in-progress text instead of the completion panel (+ the waypoint
            // arrow returned on X). Fill EVERY requirement's slot so no satisfied sibling is stomped: at
            // turn-in the whole objective is being completed, and 1.0 clears both Patrol's threshold
            // (patrolPointCount*laps=1) and Deliver's slot>0 gate.
            foreach (var req in objective.Requirements)
            {
                if (req.FirstStateSlot < ObjectiveStatePacket.SlotCount)
                    completePacket.SlotProgress[req.FirstStateSlot] = 1.0f;
            }

            quest.ObjectiveProgress[seq] = quest.ObjectiveMax[seq];
            conn.SendGamePacket(completePacket);
            MissionSyncLogger.Log(
                "NpcInteract: pre-dialog turn-in-ready mission={0} (objId={1}) seq={2} reqSlots=[{3}] all=1.0",
                missionId,
                objective.ObjectiveId,
                seq,
                string.Join(",", objective.Requirements.Select(r => r.FirstStateSlot)));
        }
    }

    private static void SendMissionCompletion(
        TNLConnection conn,
        Character character,
        CharacterQuest quest)
    {
        // Persist completion (drops the active-mission row, inserts the completed-mission row). This is
        // the single funnel every NPC completion path calls, so one hook covers them all.
        MissionPersistence.Instance.OnMissionCompleted(character.ObjectId.Coid, quest.MissionId);

        var finishObjectiveId = 0;
        var mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission != null
            && mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
        {
            finishObjectiveId = objective.ObjectiveId;
        }

        // Delay 0x2070 so client processes GiveMission before Finish. Bucket key is objective id
        // when char-only GiveMission ran (SetActive-only state); CVOGMission_Finish matches node+0x10.
        conn.ScheduleDelayedMissionFinish(quest.MissionId, finishObjectiveId);
        SendMissionRewards(conn, character, quest);

        // Guns of the Expansion (3036) turned in = player met Gunny, well past the tutorial airlock: NOW
        // re-seal it — close the big door + restore both physics barriers. Deferred to here from the fragile
        // mid-corridor collision re-seal (16341, whose barrier Creates are stripped in MapDataLoader) so a
        // re-created wall can never trap the player. See Map707Airlock.
        if (quest.MissionId == Map707Airlock.GunsOfExpansionMissionId && character?.Map != null)
        {
            character.Map.TriggerReactions(character, Map707Airlock.SealReactions);
            MissionSyncLogger.Log(
                "NpcInteract: Guns-of-Expansion ({0}) turn-in -> airlock seal reactions [{1}]",
                quest.MissionId, string.Join(",", Map707Airlock.SealReactions));
        }
    }

    internal static void PushJournalMissionList(TNLConnection conn, Character character)
    {
        var packet = ConvoyMissionsResponsePacket.FromCharacter(character);
        conn.SendGamePacket(packet);
        MissionSyncLogger.Log(
            "NpcInteract: ConvoyMissionsResponse(0x8010) missions=[{0}] (post-completion journal sync)",
            string.Join(',', packet.MissionIds));
    }

    private static void SendMissionRewards(
        TNLConnection conn,
        Character character,
        CharacterQuest quest)
    {
        var mission = AssetManager.Instance.GetMission(quest.MissionId);
        if (mission == null
            || !mission.Objectives.TryGetValue(quest.ActiveObjectiveSequence, out var objective))
        {
            return;
        }

        // v305: real mission XP + credit (Clink) grant. The turn-in reward is INDEX-DRIVEN (objective.XP/Credits
        // are 0 for turn-in objectives) — computed from the objective's XPIndex/CreditsIndex through the quest
        // level tables (adopted from SCAR's ExperienceService via MissionRewardCalculator; Default* fallbacks
        // reproduce retail values with no wad tables). Apply to persistent Stats + push the ABSOLUTE stat
        // snapshot (0x2017), NOT a GiveCredits/GiveXP delta — the client already applied its own local
        // CompleteObjective XP VFX, so a delta would double-count. Final Exam 3037 seq1 -> 8 Clink + 675 XP.
        if (character.Stats != null)
        {
            var xp = Experience.MissionRewardCalculator.ComputeMissionXp(mission, objective);
            var credits = Experience.MissionRewardCalculator.ComputeMissionCredits(mission, objective);
            if (xp > 0 || credits > 0)
            {
                if (xp > 0)
                    character.Stats.Experience += xp;
                if (credits > 0)
                    character.Stats.Currency += credits;

                character.SaveStats();
                conn.SendGamePacket(character.BuildStatsPacket());
                MissionSyncLogger.Log(
                    "NpcInteract: mission {0} completion reward xp={1} clink={2} (absolute 0x2017)",
                    quest.MissionId,
                    xp,
                    credits);
            }
        }

        // Grant the reward ITEM silently into cargo. The retail "Select A Reward" picker is retired from the
        // turn-in path (see SendNpcMissionDialog) — grant the first reward item directly (all single-reward and
        // identical-choice missions are correct; multi-distinct-choice is deferred to the picker subproject).
        if (mission.Item != null)
        {
            var rewardCbid = mission.Item.FirstOrDefault(c => c > 0);
            if (rewardCbid > 0)
            {
                LootManager.Instance.AutoLootItem(rewardCbid, character);
                MissionSyncLogger.Log(
                    "NpcInteract: granted reward item cbid={0} mission={1}",
                    rewardCbid,
                    quest.MissionId);
            }
        }
    }

    /// <summary>
    /// v300 reward picker: instantiates the mission's reward items as sector clone-object CANDIDATES (so the
    /// client's mission-complete "Select a Reward" picker can Fetch them by coid) and returns the 8-dword
    /// reward-slot array the 0x206D dialog carries. RE (CVOGCharacter DecodePacket / CDlgNPC::SetItems @0x8aa760):
    /// the 8 dwords are 4 reward slots; reward i occupies pair {2i,2i+1} = {coid.low, coid.high=0}. The client
    /// Fetch does a FULL int64 compare against the registered {coid,0}, so high MUST be 0 (not a duplicate low).
    /// Empty slots stay {-1,-1} (Fetch's (low&amp;high)==-1 guard rejects them). The valid-fetch count then drives
    /// the title: 0="Mission Complete!", 1="Your Reward:", &gt;=2="Select A Reward:". Replaces the old builder that
    /// stuffed raw CBIDs/template ids into the slots (never Fetchable → picker never rendered).
    /// </summary>
    private static int[] BuildMissionDialogRewardSlots(TNLConnection conn, Character character, int missionId)
    {
        var slots = new int[NpcMissionDialogPacket.ItemCoidSlots];
        Array.Fill(slots, -1);

        var mission = AssetManager.Instance.GetMission(missionId);
        if (mission?.Item == null)
            return slots;

        var slotIndex = 0;
        foreach (var cbid in mission.Item)
        {
            if (slotIndex >= NpcMissionDialogPacket.ItemCoidSlots / 2) // 4 reward slots
                break;
            if (cbid <= 0)
                continue;

            var coid = LootManager.Instance.CreateRewardCandidate(cbid, character);
            if (coid <= 0)
                continue;

            conn.OpenDialogRewardCoids.Add(coid);
            slots[slotIndex * 2] = (int)(coid & 0xFFFFFFFF); // pair low = coid low
            slots[slotIndex * 2 + 1] = 0;                    // pair high = 0 (client matches full int64 {coid,0})
            slotIndex++;
        }

        return slots;
    }

    /// <summary>v300: deletes the reward CANDIDATE clone-objects created for the last-opened mission dialog
    /// (removes from the map + DestroyObject to the client) so they don't leak in the sector clone list.</summary>
    internal static void ClearOpenDialogRewardCandidates(TNLConnection conn)
    {
        if (conn == null || conn.OpenDialogRewardCoids.Count == 0)
            return;

        var map = conn.CurrentCharacter?.Map;
        foreach (var coid in conn.OpenDialogRewardCoids)
        {
            map?.GetObjectByCoid(coid)?.SetMap(null);
            conn.SendGamePacket(new DestroyObjectPacket(new TFID(coid, false)));
        }
        conn.OpenDialogRewardCoids.Clear();
    }

    internal static void SendDelayedTurnInDialog(
        TNLConnection conn,
        Character character,
        TFID npcTfid,
        IReadOnlyList<int> missionIds)
    {
        if (missionIds.Contains(TutorialMissionProfile.StarterMissionId))
            conn.SendTutorialMissionDialogAffirm(character);

        var npcCbid = FindNpcByCoid(character.Map, npcTfid.Coid)?.CBID ?? 0;
        PrepareClientTurnInDialog(conn, character, npcCbid, missionIds);
        SendNpcMissionDialog(conn, character, npcTfid, missionIds);
    }

    internal static void SendNpcMissionDialog(
        TNLConnection conn,
        Character character,
        TFID npcTfid,
        IReadOnlyList<int> missionIds)
    {
        var packet = new NpcMissionDialogPacket
        {
            NpcTfid = npcTfid
        };

        // v305: reward-picker RETIRED from the turn-in path (adopting SCAR's picker-free model). We do NOT
        // populate the 0x206D reward slots: putting ANY coid there arms the client's has-rewards gate, which
        // renders "Select A Reward" and blocks Complete until a selection — and our sector-clone reward
        // candidates never resolved in the client's SetItems Fetch @0x8aa760, leaving an EMPTY field =>
        // "select a reward first" SOFTLOCK. Empty slots (all -1) => no picker, no gate, Complete works
        // immediately; the reward ITEM is granted silently in SendMissionRewards (AutoLootItem). The true
        // retail picker is deferred to a live-debugger Fetch-capture subproject. See data/re_reports/
        // scar_master_mission_comparison.md.
        var packetIds = new List<int>();
        foreach (var missionId in missionIds)
        {
            foreach (var packetId in BuildNpcMissionDialogPacketIds(missionId))
            {
                packet.MissionIds.Add(packetId);
                packetIds.Add(packetId);
            }
        }

        conn.SetOutgoingPacketTag("npc-mission-dialog");
        byte[] packetBytes;
        try
        {
            // Include opcode in buffer (+0); client FUN_00815070 reads TFID at +0x08 from buffer base.
            packetBytes = conn.SendGamePacketAndCapture(packet);
        }
        finally
        {
            conn.ClearOutgoingPacketTag();
        }

        MissionSyncLogger.Log(
            "NpcInteract: NpcMissionDialog(0x206D) npc={0} global={1} missions=[{2}] packetIds=[{3}] bytes={4} hex={5}",
            npcTfid.Coid,
            npcTfid.Global,
            string.Join(',', missionIds),
            string.Join(',', packetIds),
            packetBytes?.Length ?? 0,
            FormatPacketHex(packetBytes));
    }

    private static Creature FindNpcByCoid(SectorMap map, long coid)
    {
        if (coid <= 0)
            return null;

        if (map.GetObject(coid) is Creature byCoid && IsNpc(byCoid))
            return byCoid;

        foreach (var obj in map.Objects.Values)
        {
            if (obj.ObjectId.Coid != coid || !IsNpc(obj as Creature))
                continue;

            return (Creature)obj;
        }

        return null;
    }

    private static Creature FindNpcByCbid(SectorMap map, int npcCbid)
    {
        foreach (var obj in map.Objects.Values)
        {
            if (obj is not Creature creature || !IsNpc(creature))
                continue;

            if (creature.CBID == npcCbid)
                return creature;
        }

        return null;
    }

    private static Creature FindNpcByTfid(SectorMap map, TFID target)
    {
        return FindNpcByCoid(map, target.Coid);
    }

    private static bool IsNpc(Creature creature)
    {
        if (creature?.CloneBaseObject is not CloneBases.CloneBaseCreature cb)
            return false;

        return cb.CreatureSpecific.IsNPC != 0;
    }

    private static string FormatPacketHex(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return string.Empty;

        return string.Join(' ', bytes.Select(b => b.ToString("X2")));
    }

    private static void SendObjectiveState(
        TNLConnection conn,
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

        var packet = new ObjectiveStatePacket
        {
            ObjectiveBitmask = 1u << seq,
            MissionId = missionId,
            ActiveObjectiveSequence = seq,
            State = (int)state,
            Progress = quest.ObjectiveProgress[seq],
            MaxProgress = quest.ObjectiveMax[seq]
        };

        conn.SendGamePacket(packet);
        MissionSyncLogger.Log(
            "NpcInteract: ObjectiveState(0x2071) mission={0} (objId={1}) seq={2} state={3} progress={4}/{5}",
            quest.MissionId,
            missionId,
            seq,
            state,
            packet.Progress,
            packet.MaxProgress);
    }
}