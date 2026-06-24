namespace AutoCore.Game.Managers;

using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Mission.Requirements;
using AutoCore.Game.Packets.Global;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Utils;

public static class NpcInteractHandler
{
    private const int TutorialMissionId = 554;
    private const int TutorialTurnInObjectiveId = 714;
    private const int TutorialFollowUpMissionId = 3032;
    private const int RogersNpcCbid = 2477;
    private static readonly Dictionary<int, int> ImplicitMissionPrereqs = new()
    {
        [TutorialFollowUpMissionId] = TutorialMissionId,
    };

    private static readonly Dictionary<int, int> TutorialFollowUpMissions = new()
    {
        [TutorialMissionId] = TutorialFollowUpMissionId,
    };

    private static Dictionary<int, List<int>> _missionsByNpc;
    private static readonly object IndexLock = new();

    public static void HandleUseObject(TNLConnection conn, UseObjectPacket packet)
    {
        var character = conn.CurrentCharacter;
        if (character?.Map == null)
            return;

        var targetCoid = ResolveTargetCoid(packet);
        Logger.WriteLog(LogType.Debug,
            "UseObject: char={0} useType={1} target={2} resolvedCoid={3}",
            character.Name,
            packet.UseType,
            packet.Target,
            targetCoid);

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
        if (packet.MissionId == TutorialTurnInObjectiveId && packet.Accepted)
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
        if (packet.MissionId == TutorialTurnInObjectiveId)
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

        GrantMission(conn, character, packet.MissionId);
    }

    /// <summary>
    /// Tutorial turn-in sends mission id 554 only (single dialog, no Biomek 714 picker).
    /// </summary>
    private static IReadOnlyList<int> BuildNpcMissionDialogPacketIds(int missionId) =>
        [missionId];

    private static long ResolveTargetCoid(UseObjectPacket packet)
    {
        if (packet.Target.Coid > 0)
            return packet.Target.Coid;

        // Retail client sends target object coid in the useType field (see log-auth: useType=18098 = Rogers coid).
        if (packet.UseType > 0)
            return packet.UseType;

        return packet.Target.Coid;
    }

    private static List<int> ResolveDialogResponseMissions(Character character, int packetMissionId, int npcCbid)
    {
        // Client echoes objective id 714 on turn-in OK (accepted=false). Only remap when the player
        // actually has a deliver turn-in here — never treat as retail mission 714 ("Bastions II").
        if (packetMissionId == TutorialTurnInObjectiveId)
        {
            var hasTurnIn = character.CurrentQuests.Any(q =>
                q.MissionId == TutorialMissionId && HasDeliverTurnIn(q, npcCbid));

            if (hasTurnIn)
                packetMissionId = TutorialMissionId;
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

        return false;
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

        if (deliver == null)
            return false;

        var seq = quest.ActiveObjectiveSequence;
        var required = deliver.NumToDeliver > 0 ? deliver.NumToDeliver : quest.ObjectiveMax[seq];
        quest.ObjectiveProgress[seq] = required;

        Logger.WriteLog(LogType.Debug,
            "NpcInteract: dialog turn-in mission={0} seq={1} npc={2}",
            missionId,
            seq,
            npcCbid);

        var hasNext = mission.Objectives.Values.Any(o => o.Sequence > seq);
        if (hasNext)
        {
            SendObjectiveState(conn, character, quest, MissionObjectiveState.Update);
            quest.ActiveObjectiveSequence = mission.Objectives.Values
                .Where(o => o.Sequence > seq)
                .Min(o => o.Sequence);
            SendObjectiveState(conn, character, quest, MissionObjectiveState.New);
            return true;
        }

        quest.State = 1;
        character.CompletedMissionIds.Add(missionId);
        SendMissionCompletion(conn, character, quest);
        character.CurrentQuests.Remove(quest);

        if (missionId == TutorialMissionId)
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

    private static void GrantMission(TNLConnection conn, Character character, int missionId)
    {
        if (character.CurrentQuests.Any(q => q.MissionId == missionId))
            return;

        var quest = new CharacterQuest(missionId, 0);
        quest.PopulateFromAssets();
        character.CurrentQuests.Add(quest);

        Logger.WriteLog(LogType.Debug,
            "NpcInteract: granted mission {0} to {1} via dialog",
            missionId,
            character.Name);

        // 0x2071 New triggers CVOGJournal_RefreshUI (requires client+0xE98 — map 707 stage3 sets UsingVehicle=false).
        SendObjectiveState(conn, character, quest, MissionObjectiveState.New);

        MissionSyncLogger.Log(
            "NpcInteract: granted mission {0} after MissionDialogResponse",
            missionId);

        conn.TryFireTutorialGateOnMissionGrant(character, missionId);

        // Prereq journal entry should already be cleared by 0x2070 at turn-in (CVOGMission_Finish).
    }

    private static List<int> GetFollowUpOffers(Character character, int npcCbid, int completedMissionId)
    {
        var offers = GetOfferableMissions(character, npcCbid);

        if (TutorialFollowUpMissions.TryGetValue(completedMissionId, out var followUp)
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

        if (ImplicitMissionPrereqs.TryGetValue(missionId, out var implicitReq)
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
            var slot = deliver.FirstStateSlot;
            if (slot >= ObjectiveStatePacket.SlotCount)
                continue;

            var completePacket = new ObjectiveStatePacket
            {
                ObjectiveBitmask = 0u,
                MissionId = objective.ObjectiveId,
                UseSlotProgress = true,
            };
            completePacket.SlotProgress[slot] = 1.0f;

            quest.ObjectiveProgress[seq] = quest.ObjectiveMax[seq];
            conn.SendGamePacket(completePacket);
            MissionSyncLogger.Log(
                "NpcInteract: pre-dialog deliver-complete mission={0} (objId={1}) seq={2} slot={3} progress=1.0",
                missionId,
                objective.ObjectiveId,
                seq,
                slot);
        }
    }

    private static void SendMissionCompletion(
        TNLConnection conn,
        Character character,
        CharacterQuest quest)
    {
        // Pre-dialog already sent 0x2071 Update progress=max. Duplicate OK-time Update can
        // corrupt instance+0x14c before CVOGMission_Finish (Ghidra gate @ 0x00533f90:85-87).
        conn.SendTutorialMissionPrimeBeforeFinish(character, quest.MissionId);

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

        if (objective.XP > 0)
        {
            conn.SendGamePacket(new GiveXPPacket { Amount = objective.XP });
            MissionSyncLogger.Log(
                "NpcInteract: GiveXP(0x205F) mission={0} amount={1}",
                quest.MissionId,
                objective.XP);
        }

        if (objective.Credits > 0)
        {
            conn.SendGamePacket(new GiveCreditsPacket { Amount = objective.Credits });
            MissionSyncLogger.Log(
                "NpcInteract: GiveCredits(0x205E) mission={0} amount={1}",
                quest.MissionId,
                objective.Credits);
        }
    }

    private static int[] BuildMissionDialogItemCoids(int missionId, byte activeSeq = 0)
    {
        // Client 0x206D initializes unset slots to 0xFFFFFFFF before ApplyDialogContext; zeros wipe
        // char+0x508 node+0x18 dialog vars seeded by GiveMission (Ghidra FUN_0052c700).
        var coids = new int[NpcMissionDialogPacket.ItemCoidSlots];
        Array.Fill(coids, -1);
        var mission = AssetManager.Instance.GetMission(missionId);
        if (mission == null)
            return coids;

        var slot = 0;
        if (mission.ItemTemplate != null)
        {
            foreach (var templateId in mission.ItemTemplate)
            {
                if (templateId <= 0 || slot >= coids.Length)
                    continue;

                coids[slot++] = templateId;
            }
        }

        if (mission.Item != null)
        {
            foreach (var itemId in mission.Item)
            {
                if (itemId <= 0 || slot >= coids.Length)
                    continue;

                coids[slot++] = itemId;
            }
        }

        if (slot == 0
            && mission.Objectives.TryGetValue(activeSeq, out var objective)
            && objective.Credits > 0
            && slot < coids.Length)
        {
            coids[slot++] = objective.Credits;
        }

        return coids;
    }

    internal static void SendDelayedTurnInDialog(
        TNLConnection conn,
        Character character,
        TFID npcTfid,
        IReadOnlyList<int> missionIds)
    {
        if (missionIds.Contains(TutorialMissionId))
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

        var packetIds = new List<int>();
        foreach (var missionId in missionIds)
        {
            var activeSeq = character.CurrentQuests
                .FirstOrDefault(q => q.MissionId == missionId)
                ?.ActiveObjectiveSequence ?? (byte)0;
            var itemCoids = BuildMissionDialogItemCoids(missionId, activeSeq);

            foreach (var packetId in BuildNpcMissionDialogPacketIds(missionId))
            {
                packet.MissionIds.Add(packetId);
                packet.MissionItemCoids.Add(itemCoids);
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