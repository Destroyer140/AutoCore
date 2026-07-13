namespace AutoCore.Game.TNL;

using System.IO;
using System.Text;
using AutoCore.Game.Constants;
using AutoCore.Game.Managers;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Mission;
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
    // R7 Stage 0: TutorialMissionProfile.StarterMissionId(554)/TutorialMissionProfile.StarterTurnInObjectiveId(714)/TutorialMissionProfile.FollowUpMissionId(3032) moved to the
    // shared TutorialMissionProfile (was duplicated with NpcInteractHandler). R7 Stage 2: the tutorial-hardcoded
    // grant-reaction consts (14137 GiveMission, 17935 SetActiveObjective) + the activator-variant fan-out are gone —
    // the on-load grant is fully data-driven via SectorMap.FireOnLoadPlayerMissions (gv1-derived per map).
    private const string MissionSyncBuildTag = BuildInfo.MissionSyncBuildTag;
    private IReadOnlyList<long> _sectorHashPrimeQueue;
    private int _sectorHashPrimeIndex;
    private bool _sectorHashPrimeComplete;
    private long _tutorialGrantDueMs;
    private const int MissionFinishDelayMs = 100;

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

    private long _pendingMissionFinishDueMs;
    private int _pendingMissionFinishId;
    private int _pendingMissionFinishObjectiveId;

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
        _pendingMissionFinishDueMs = 0;
        _pendingMissionFinishId = 0;
        _pendingMissionFinishObjectiveId = 0;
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
        if (character?.Map == null)
            return;

        if (_sectorHashPrimeQueue != null)
            return;

        // R2: prime the mission reactions on ANY map. GetMissionReactionPrimeCoids returns a bounded set
        // (empty on maps with no mission reactions → completes immediately, same as pre-R2 behavior).
        _sectorHashPrimeQueue = character.Map.GetMissionReactionPrimeCoids();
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
        if (_sectorHashPrimeComplete || character?.Map == null)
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
        if (_sectorHashPrimeComplete || character?.Map == null)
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
        if (character?.Map == null)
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
        if (character?.Map == null)
            return true;

        // Grant only after THIS map's mission-reaction prime is complete — a partial e8f4/e5c0 makes the 0x206C
        // forward a no-op (client_probe MISS). Maps with no mission reactions get an empty prime queue, so
        // BeginStaggeredSectorHashPrime marks it complete immediately and the grant proceeds without waiting.
        BeginStaggeredSectorHashPrime(character);
        return _sectorHashPrimeComplete;
    }

    /// <summary>True once this session's map has a non-empty mission-reaction prime queue (initialized in sectorReady).</summary>
    private bool HasMissionPrimeQueue => _sectorHashPrimeQueue is { Count: > 0 };

    /// <summary>v300 reward picker: coids of the mission-reward CANDIDATE clone-objects created for the
    /// currently-open mission dialog. They exist only so the client's reward picker can Fetch them by coid;
    /// deleted (map-removed + DestroyObject) when a new dialog opens or on turn-in. See mission-journal-system.</summary>
    internal List<long> OpenDialogRewardCoids { get; } = new();

    /// <summary>v302: (missionId,seq) of turn-in objectives whose PATROL sub-requirement the server has already
    /// marked satisfied on the client (e.g. Final Exam seq1 "Follow waypoints"), so it isn't re-sent every tick
    /// while parked on the waypoint. The objective still awaits the Deliver (talk-to-NPC) turn-in.</summary>
    internal HashSet<(int mission, byte seq)> PatrolSatisfiedTurnIns { get; } = new();

    /// <summary>
    /// Client journal can retain retail mission 714 after dual-entry picker Accept — scrub via 0x20B2.
    /// </summary>
    internal void ScrubRetailMission714FromClient(string reason)
    {
        var packet = new FailMissionPacket { MissionId = TutorialMissionProfile.StarterTurnInObjectiveId };
        SendGamePacket(packet);
        MissionSyncLogger.Log(
            "NpcInteract: FailMission(0x20B2) mission=714 scrub retail Biomek stub reason={0} build={1}",
            reason,
            MissionSyncBuildTag);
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

        if (missionId == TutorialMissionProfile.StarterMissionId)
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
            MissionId = TutorialMissionProfile.StarterMissionId,
            AddMission = true,
            ObjectiveBitmask = 1u
        };
        SendGamePacket(addPacket);
        LogMissionPacketHex("MissionUpdate(0x205B) add", addPacket);
        MissionSyncLogger.Log(
            "NpcInteract: pre-dialog MissionUpdate(0x205B) mission={0} add=True (affirm before 0x206D) build={1}",
            TutorialMissionProfile.StarterMissionId,
            MissionSyncBuildTag);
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
            character.CompletedMissionIds.Remove(TutorialMissionProfile.StarterMissionId);
            character.TutorialGiveMissionDispatched = false;
            character.CurrentQuests.RemoveAll(q => q.MissionId == TutorialMissionProfile.StarterMissionId);
        }

        _sectorReadyAtMs = Environment.TickCount64;
        _missionSyncCharacter = character;
        _missionSyncInitialDueMs = _sectorReadyAtMs + MissionSyncInitialDelayMs;
        _missionSyncFallbackDueMs = _sectorReadyAtMs + MissionSyncFallbackMs;

        // R2: initialize the mission-reaction prime for ANY map (empty queue on ordinary maps → completes
        // immediately). Arm the early-grant timer only when this map actually has mission reactions to prime.
        BeginStaggeredSectorHashPrime(character);
        if (HasMissionPrimeQueue)
            _tutorialGrantDueMs = _sectorReadyAtMs + TutorialGrantAfterStage3Ms;

        NetworkBurstLogger.LogEvent(
            PlayerCoid,
            character.Name,
            $"sectorReady map={character.Map?.ContinentId} missionPrime={HasMissionPrimeQueue} grantIn={TutorialGrantAfterStage3Ms}ms fallback={MissionSyncInitialDelayMs}ms");
    }

    internal void TryRunScheduledMissionSync()
    {
        if (_missionSyncCharacter == null)
            return;

        var now = Environment.TickCount64;
        var hasMissionPrime = HasMissionPrimeQueue; // true on 707 (identical) + on content maps with mission reactions

        if (hasMissionPrime && !_tutorialReplayDone)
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

        // Scheduled fallback: on mission maps, still wait for the prime to complete so the grant's 0x206C
        // forward isn't a client-side no-op (ordinary maps have no prime and fire immediately as before).
        if (!_missionSyncInitialFired && now >= _missionSyncInitialDueMs
            && (!hasMissionPrime || IsTutorialGrantReady(_missionSyncCharacter)))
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

        var hasMissionPrime = HasMissionPrimeQueue; // true on 707 (identical) + on content maps with mission reactions
        if (hasMissionPrime)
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

        // R7 Stage 3: a map with an on-load mission grant (HasMissionPrimeQueue — true on 707) gets the 12s
        // fallback retry, so don't mark synced until that window passes. Maps with no on-load grant mark synced
        // immediately. Behavior-identical on 707 (prime queue is populated), generalized off the 707 literal.
        if (!force && !HasMissionPrimeQueue)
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
        // R7 Stage 3: gate on HasMissionPrimeQueue (true on 707) so any on-load-grant map schedules the refresh;
        // the inner check is keyed on TutorialGiveMissionDispatched + quest count, not a hardcoded mission id.
        if (HasMissionPrimeQueue)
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
        // NOTE (v299): the v298 else-branch that re-sent PushJournalMissionList (0x8010) + SendObjectiveStatePackets
        // on map entry was REMOVED. Ghidra RE (CVOGCharacter::DecodePacket @0x534bd0) showed 0x8010 only feeds the
        // CONVOY roster (never the personal journal +0x540), and a 0x2071 is a no-op unless the mission is already
        // in the journal. A carried mission is now repopulated the correct way: the CreateCharacterExtended quest
        // tail (CharacterQuest.Write, fixed record layout) rebuilds +0x540 + the active objective on every map
        // rebuild. See memory carried-mission-lost-on-transfer.md.

        // v306 Mission Inventory: re-emit the active quests' GiveItemOnStart items (e.g. mission 3979's GPS Unit)
        // on map entry. The client rebuilds its inventory from the create stream on every map, so a quest item
        // granted on a previous map (the GPS on 693) would otherwise be gone before its turn-in NPC (Kid Gareth
        // on 558). reGrant destroys the stale coids + re-creates fresh ones. No-op unless an active quest's
        // active objective has a GiveItemOnStart Deliver requirement. Runs once per map entry (post _missionsSynced).
        foreach (var quest in character.CurrentQuests)
            NpcInteractHandler.GrantQuestDeliverItems(this, character, quest, reGrant: true);

        // Cargo persistence: re-instance + re-emit the character's cargo on map entry (same once-per-entry
        // window as the mission-item re-emit). Restores from DB on a fresh login; re-instances the in-memory
        // grid with fresh coids on a transition — the client rebuilds its inventory per map, so without this
        // cargo appears wiped after a transition and empty after a relog.
        CargoPersistence.RestoreOnEntry(character);

        MissionSyncLogger.Log(
            "MissionSync DONE char={0} reason={1} build={2}",
            character.Name,
            reason,
            MissionSyncBuildTag);
    }

    private static bool ShouldSkipTutorialClientGrant(Character character, string reason, out string skipDetail)
    {
        skipDetail = null;
        var map = character.Map;
        if (map == null)
            return true;

        // R2: fire the map's on-load GiveMission grant on ANY map that has one (was 707-only). Skip only when
        // there is no per-player on-load reaction chain to fire (GetPerPlayerLoadReactionCoids is empty when
        // MapData.PerPlayerLoadTrigger < 0). FireOnLoadPlayerMissions itself is already map-generic.
        if (map.GetPerPlayerLoadReactionCoids().Count == 0)
        {
            skipDetail = "no on-load grant reaction";
            return true;
        }

        // Don't re-grant the already-completed tutorial mission on 707 (its session state is cleared on entry).
        if (map.ContinentId == 707 && character.CompletedMissionIds.Contains(TutorialMissionProfile.StarterMissionId))
        {
            skipDetail = $"mission {TutorialMissionProfile.StarterMissionId} completed";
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

        // Authentic data-driven grant (supersedes the retired hardcoded 14137/554 replay + activator fan-out +
        // TrackTutorialMissionOnServer): fire the map's onstart per-player GiveMission reaction(s) through the
        // normal reaction path with the CHARACTER as activator (the char TFID seeds the client's +0x508/+0x548
        // mission buckets — the proven grant path). HandleGiveMission grants+tracks server-side from the
        // reaction's gv1 (554 on 707, the race starter on the Biomek/Mutant maps); TriggerReactionsInternal
        // forwards the 0x206C GroupReactionCall with the correct activator TFID. One mechanism, every map.
        MissionSyncLogger.Log(
            "MissionSync: fire on-load grant char={0} activator={1} reason={2} quests_before={3} build={4}",
            character.Name,
            character.ObjectId,
            reason,
            character.CurrentQuests.Count,
            MissionSyncBuildTag);

        character.Map.FireOnLoadPlayerMissions(character);
        character.TutorialGiveMissionDispatched = true;
        _tutorialReplayDone = true;

        NetworkBurstLogger.LogEvent(
            PlayerCoid,
            character.Name,
            $"missionSync reason={reason} onload-grant");
    }

    /// <summary>
    /// Second-chance grant if the initial on-load batch did not land client-side (the 12s tutorial fallback
    /// window). R7 Stage 2: re-fires the SAME data-driven grant (FireOnLoadPlayerMissions) as the primary
    /// path, replacing the retired hardcoded-14137 replay + 3-variant activator fan-out. HandleGiveMission is
    /// idempotent (it skips an already-tracked mission), so a redundant fallback after a successful primary
    /// grant is a server-side no-op; the client's GiveMission is likewise idempotent on a mission already in
    /// its journal.
    /// </summary>
    private void RetryTutorialGiveMission(Character character, string reason)
    {
        // R7 Stage 3: only maps with an on-load grant (HasMissionPrimeQueue — true on 707) run the fallback retry.
        if (!HasMissionPrimeQueue)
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
            "MissionSync: retry data-driven on-load grant char={0} reason={1} quests_before={2} build={3}",
            character.Name,
            reason,
            character.CurrentQuests.Count,
            MissionSyncBuildTag);

        character.Map.FireOnLoadPlayerMissions(character);
        character.TutorialGiveMissionDispatched = true;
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