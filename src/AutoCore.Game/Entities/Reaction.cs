namespace AutoCore.Game.Entities;

using System.Linq;
using AutoCore.Game.Constants;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Utils;

public enum ReactionType : byte
{
    Activate = 0,
    Deactivate = 1,
    Create = 2,
    Delete = 3,
    MakeFriend = 4,
    MakeEnemy = 5,
    MakeInvincible = 6,
    MakeNotInvincbile = 7,
    Death = 8,
    TakeArena = 9,
    TransferMap = 10,
    ClientText = 11,
    SkillCast = 12,
    VariableSet = 13,
    VariableAdd = 14,
    VariableSub = 15,
    Enable = 16,
    Disable = 17,
    Text = 18,
    ResetTrigger = 19,
    SetFaction = 20,
    ResetFaction = 21,
    SetFactionFromVar = 22,
    SetHP = 23,
    Boost = 24,
    RemoveFromInv = 25,
    AdjustCredits = 26,
    AddSkillPoints = 27,
    AddXP = 28,
    MarkRepairStation = 29,
    GiveMission = 30,
    CompleteObjective = 31,
    UnlockContObj = 32,
    AddMissionString = 33,
    DelMissionString = 34,
    AddWaypoint = 35,
    DelWaypoint = 36,
    GiveMissionDialog = 37,
    GiveItemNumCBID = 38,
    GiveItemNumCBIDGen = 39,
    OpenBodyShop = 40,
    OpenRefinery = 41,
    OpenGarage = 42,
    SetPath = 43,
    SetPatrolDistance = 44,
    Teleport = 45,
    TimerStart = 46,
    TimerStop = 47,
    VariableSetRandom = 48,
    VariableMul = 49,
    VariableDiv = 50,
    GiveMedal = 51,
    OpenStore = 52,
    SetTeamFaction = 53,
    ResetTeamFaction = 54,
    SetTeamFactionFromVar = 55,
    AddPoints = 56,
    ResetPoints = 57,
    OpenArena = 58,
    OpenClanManager = 59,
    SetActiveObjective = 60,
    ProgressBar = 61,
    SetMapWaypoint = 62,
    SetMapDynamicWaypoint = 63,
    SetStatusText = 64,
    SetProgressBar = 65,
    RemoveProgressBar = 66,
    RemoveText = 67,
    RemoveMapWaypoint = 68,
    RemoveMapDynamicWaypoint = 69,
    RelockContObj = 70,
    OpenSkillTrainer = 71,
    FailMission = 72,
    SpawnCollide = 73,
    FirstTimeEvent = 74,
    OpenDialog = 75,
    PlayMusic = 76,
    Path = 77,
    CaptureOutpost = 78,
    SetLevel = 79,
    GiveRespec = 80,
    RollFromLootTable = 81,
    TimerPause = 82,
    TaxiStops = 83,
    RaceWaypointReached = 84,
    StartRaceTimer = 85,
    OpenMailBox = 86,
    OpenAuctionHouse = 87
}

public enum ReactionWaypointType
{
    Kill = 0,
    Protect = 1,
    Interact = 2
}

public enum ReactionTextType
{
    ChoiceDialog = 0,
    OKDialog = 1,
    ScreenTop = 2,
    ChatQueue = 3
}

public enum ReactionTextParamType
{
    Variable = 0,
    PlayerName = 1,
    PlayerClass = 2,
    PlayerRace = 3,
    FactionName = 4,
    ObjectName = 5,
    ObjectClass = 6
}

public enum ReactionTextTargetType
{
    Client = 0,
    Convoy = 1,
    Global = 2
}

public class Reaction : ClonedObjectBase
{
    public ReactionTemplate Template { get; }

    public Reaction(ReactionTemplate template)
    {
        Template = template;
    }

    public bool CanTrigger(ClonedObjectBase activator)
    {
        if (activator is null || activator.Map is null)
            return false;

        if (Template.Conditions.Count > 0)
        {
            foreach (var condition in Template.Conditions)
            {
                var conditionSatisfied = condition.Check(activator);
                if (conditionSatisfied && !Template.AllConditionsNeeded)
                    break;

                if (!conditionSatisfied && Template.AllConditionsNeeded)
                    return false;
            }
        }

        return true;
    }

    public bool TriggerIfPossible(ClonedObjectBase activator)
    {
        if (!CanTrigger(activator))
            return false;

        switch (Template.ReactionType)
        {
            case ReactionType.Boost:
            {
                // TEMPORARY DIAGNOSTIC (2026-07-06): re-enabling the REAL client-side boost forward to
                // live-debug CVOGReaction::DoAction case 0x18 with PDB ground truth now in hand (found
                // it reads the target's live hkRigidBody and calls hkRigidBody::setLinearVelocity - a
                // legitimate Havok call, not obviously dead). The v157/v165 history below documents WHY
                // this was disabled and replaced with a skill-effect workaround - do not lose that
                // context when reverting after the test.
                //
                // 2026-07-06 correction: the "LOCAL-flag" fix below (Global=false, hardcoded) assumed
                // the vehicle is scoped client-side LOCAL via ObjectLocalScopeAlways. That call is
                // actually commented out in TNLConnection.Sector.cs (disabled earlier to fix a duplicate-
                // ghost bug), so the vehicle is really registered client-side under Global=true, matching
                // its own creation packet (Vehicle.SetCoid(coid,true)). Forwarding Global=false sent the
                // client's CVOGEntityList_LookupByCoid to the wrong (local) table -> miss -> NULL
                // activator -> empty target list -> DoAction's per-target loop body never even entered
                // (confirmed live: breakpoints at both the loop's first target-processing instruction and
                // the velocity check inside it never fired). Forward the activator's REAL scope flag
                // instead of guessing, so this stays correct regardless of future scoping changes.
                if (activator?.Map == null)
                    return true;

                var boostConn = (activator.GetAsCharacter() ?? activator.GetSuperCharacter(false))?.OwningConnection;
                if (boostConn == null)
                    return true;

                var localActivatorTfid = new TFID(activator.ObjectId.Coid, activator.ObjectId.Global);
                activator.Map.SendGroupReactionCall(boostConn, localActivatorTfid, new List<long> { Template.COID });

                Logger.WriteLog(LogType.Debug,
                    "Boost reaction {0}: DIAGNOSTIC forward with activator coid={1} global={2}",
                    Template.COID, activator.ObjectId.Coid, activator.ObjectId.Global);
                return false; // sent our own corrected forward; suppress the generic (wrong-flag) one

                // --- ORIGINAL WORKAROUND HISTORY (restore this block to revert the diagnostic above) ---
                // Booster pad. Client case 0x18 reads the impulse magnitude from GetValue(GenericVar1) on the
                // CLIENT's variable manager. AutoCore never otherwise syncs variable VALUES to the client, so
                // that var is 0 there -> magnitude 0 -> no impulse (the long-standing dead booster). FIX: push
                // the magnitude variable to the client in the SAME 0x206C, BEFORE the boost reaction entry, so
                // GetValue(GenericVar1) returns the real value when the client runs case 0x18. (Diagnostic
                // confirmed activator=Vehicle and serverVar non-zero, so the client-side magnitude was the gap.)
                //
                // Activator resolution: live-debug (bp @ ExecuteDispatcher 0x57c500) proved the forwarded boost
                // REACHES case 0x18 but with a NULL activator (param_1=0) -> empty activator list -> no impulse,
                // which is why the bit5/dir breakpoints never tripped. The client's 0x206C handler resolves the
                // activator via CVOGEntityList_LookupByCoid, which picks the LOCAL-vs-GLOBAL lookup table BY the
                // TFID's global flag. The player vehicle is LOCAL-scoped on the client (ObjectLocalScopeAlways in
                // TNLConnection.Sector.cs:99 / TNLConnection.cs:67) yet its COID is marked global=true
                // (Vehicle.SetCoid(coid,true)). Forwarding global=true sends the client searching the GLOBAL table
                // for a car that lives in the LOCAL one -> NULL. Forward under the LOCAL flag so it resolves.
                // HICCUP TEST (v157): the 0x206C boost forward is DISABLED. The client's case-0x18 impulse
                // is a dead no-op on the FIXED own car anyway, and the brief "Lost connection" on each pad
                // hit PERSISTED after the position-nudge was reverted -> this pre-existing forward is the
                // prime suspect. If the hiccup stops with it off, the forward (0x206C/LogicStateChange) is
                // the culprit; the pad then stays a clean no-op until a real boost exists.
                //
                // v165: the case-0x18 impulse is dead on the FIXED kinematic car (reads motion+0x40
                // velocity = always 0 -> bails), so instead fire our WORKING 0x2031 skill-status-effect
                // at the DRIVER'S CHARACTER (live-debug 2026-07-03: char-target resolves the vehicle via
                // char.vtbl+0x214 and SetTopSpeedCap runs; a vehicle-target's veh+0xac back-link is null).
                // This applies a real speed buff the client honors. Wave-6 RE (VERIFIED): the actual
                // boost = veh+0x12c (boost level), clamped by veh+0x12e (CEILING), which the 0x2031
                // handler sets from the target aux field (+0x12). For fc<=1 skills the applied boost =
                // ceiling * fc (973 fc=0.1). We were sending aux=0 => ceiling 0 => boost clamped to 0
                // (UI showed "+10%" but the car never actually sped up). So send a HIGH ceiling: with
                // 973 (fc=0.1), ceiling C gives boost ~0.1*C. Tune BoostPadCeiling for the launch feel.
                // NOTE: each hit still triggers the known energy/mana UI runaway (stubbed stat) — separate.
                // v167: strong skill so the pad delivers MASSIVE acceleration (car hits its chassis
                // top-speed cap 111km/h instantly). Speed itself can't exceed 111 (client-side chassis
                // absolute; GetEffectiveTopSpeed=min(limiter,absolute), no ghost field) — the "throw"
                // must come from that momentum + ramp geometry + the client airborne physics. 3599
                // "Self Speed Boost" fc=2.0 = insane accel (its boss-skill AoE-damage secondary is
                // harmless self-cast, no enemy). Ceiling nonzero keeps the energy runaway gone.
                // const int BoostPadSkillId = 3599;       // "Self Speed Boost" (fc=2.0, insane accel)
                // const ushort BoostPadSkillLevel = 1;
                // const ushort BoostPadCeiling = 2000;    // veh+0x12e (nonzero = no energy runaway)
                //
                // var charTfid = new TFID(boostChar.ObjectId.Coid, boostChar.ObjectId.Global);
                // var boostPacket = new SkillStatusEffectPacket
                // {
                //     SkillId = BoostPadSkillId,
                //     Level = BoostPadSkillLevel,
                //     Duration = 0,        // pkt+0x10 = cast DELAY ms; 0 = immediate
                //     CooldownFlag = 0,    // proven path: caster's skill list (auto-adds from catalog)
                //     Caster = charTfid,
                // };
                // boostPacket.Targets.Add((charTfid, 0, BoostPadCeiling)); // aux = boost ceiling (veh+0x12e)
                // conn.SendGamePacket(boostPacket);
                //
                // Logger.WriteLog(LogType.Debug,
                //     "Boost reaction {0}: fired 0x2031 skill {1} L{2} ceiling={3} at char#{4} (pad var[{5}]={6})",
                //     Template.COID, BoostPadSkillId, BoostPadSkillLevel, BoostPadCeiling, boostChar.ObjectId.Coid,
                //     Template.GenericVar1, magnitude.ToString("0.###"));
                // return false; // handled locally via the skill effect; do NOT forward the dead impulse
            }

            case ReactionType.Activate:
            case ReactionType.Enable:
                // Pass-through to the client (LogicStateChange), AND cascade: "Activate &lt;trigger&gt;"
                // fires that trigger's reactions server-side. This is how gate physics-removers run —
                // e.g. 16307 Activate trigger 16305 -> 16305's reaction 16306 Delete the collision box.
                HandleActivateCascade(activator);
                return true;

            case ReactionType.MakeInvincible:
                return HandleSetInvincible(activator, true);

            case ReactionType.MakeNotInvincbile:
                return HandleSetInvincible(activator, false);

            case ReactionType.SetFactionFromVar:
                return HandleSetFactionFromVar(activator);

            case ReactionType.Deactivate:
            case ReactionType.Disable:
            case ReactionType.Death:
            // Client-side cosmetic/effect reactions: forwarded to the client via 0x206C (no server
            // state to change). Explicitly listed so they don't spam the "Unhandled reaction type"
            // error.
            case ReactionType.SkillCast:
            case ReactionType.Teleport:
            case ReactionType.SetPath:
            case ReactionType.Path:
            case ReactionType.PlayMusic:
            case ReactionType.FirstTimeEvent:
            case ReactionType.OpenDialog:
            case ReactionType.OpenBodyShop:
            case ReactionType.OpenRefinery:
            case ReactionType.OpenGarage:
            case ReactionType.OpenStore:
            case ReactionType.OpenArena:
            case ReactionType.OpenClanManager:
            case ReactionType.OpenSkillTrainer:
            case ReactionType.SpawnCollide:
            case ReactionType.CaptureOutpost:
            case ReactionType.SetPatrolDistance:
            case ReactionType.TimerStart:
            case ReactionType.TimerStop:
            case ReactionType.SetFaction:
            case ReactionType.ResetFaction:
            case ReactionType.MakeFriend:
            case ReactionType.MakeEnemy:
            case ReactionType.SetTeamFaction:
            case ReactionType.ResetTeamFaction:
            case ReactionType.SetTeamFactionFromVar:
                // These are primarily handled client-side
                // The LogicStateChangePacket tells the client to activate/deactivate objects
                return true;

            case ReactionType.VariableSet:
            case ReactionType.VariableSetRandom:
                return HandleVariableSet(activator);

            case ReactionType.Delete:
                return HandleDelete(activator);

            case ReactionType.UnlockContObj:
                return HandleUnlockContObj(activator);

            case ReactionType.RelockContObj:
                return HandleRelockContObj(activator);

            case ReactionType.SetActiveObjective:
                return HandleSetActiveObjective(activator);

            case ReactionType.GiveMission:
                return HandleGiveMission(activator);

            case ReactionType.CompleteObjective:
                return HandleCompleteObjective(activator);

            case ReactionType.FailMission:
                return HandleFailMission(activator);

            case ReactionType.AddMissionString:
            case ReactionType.DelMissionString:
                // Client-authoritative journal strings: the client self-applies via the 0x206C forward
                // (CVOGSectorMap::Add/DelMissionString). No server-side string store yet (persistence TODO).
                Logger.WriteLog(LogType.Debug, $"MissionString reaction {Template.ReactionType} {Template.COID} (forward-only)");
                return true;

            case ReactionType.GiveMissionDialog:
                return HandleGiveMissionDialog(activator);

            case ReactionType.AddWaypoint:
            case ReactionType.DelWaypoint:
            case ReactionType.SetMapWaypoint:
            case ReactionType.SetMapDynamicWaypoint:
            case ReactionType.RemoveMapWaypoint:
            case ReactionType.RemoveMapDynamicWaypoint:
                // Waypoint reactions are client-side
                return true;

            case ReactionType.Text:
            case ReactionType.ClientText:
            case ReactionType.SetStatusText:
            case ReactionType.RemoveText:
                // Text/UI reactions are client-side
                return true;

            case ReactionType.SetProgressBar:
            case ReactionType.RemoveProgressBar:
            case ReactionType.ProgressBar:
                // Progress bar reactions are client-side
                return true;

            case ReactionType.Create:
                return HandleCreate(activator);

            case ReactionType.TransferMap:
                return HandleTransferMap(activator);

            case ReactionType.MarkRepairStation:
                return HandleMarkRepairStation(activator);

            case ReactionType.ResetTrigger:
                return HandleResetTrigger(activator);

            case ReactionType.RollFromLootTable:
                return HandleRollFromLootTable(activator);

            default:
                Logger.WriteLog(LogType.Error, $"Unhandled reaction type: {Template.ReactionType} for reaction {Template.COID}!");
                return true;
        }
    }

    private bool HandleGiveMission(ClonedObjectBase activator)
    {
        var missionId = Template.GenericVar1;
        Logger.WriteLog(LogType.Debug,
            "Mission reaction GiveMission triggered for reaction {0} mission={1}",
            Template.COID,
            missionId);

        if (missionId <= 0)
            return true;

        var character = GetCharacterFromActivator(activator);
        if (character == null)
            return true;

        if (character.CurrentQuests.Any(q => q.MissionId == missionId))
        {
            Logger.WriteLog(LogType.Debug,
                "GiveMission: mission {0} already tracked for {1}",
                missionId,
                character.Name);
            return true;
        }

        var quest = new CharacterQuest(missionId, 0);
        quest.PopulateFromAssets();
        character.CurrentQuests.Add(quest);
        MissionPersistence.Instance.OnQuestChanged(character, quest); // persist the accepted mission
        Logger.WriteLog(LogType.Debug,
            "GiveMission: tracked mission {0} on server for {1}",
            missionId,
            character.Name);

        return true;
    }

    /// <summary>
    /// Scripted objective completion (reaction type 31). Mirrors the server-side objective advance ONLY;
    /// the client self-completes via the forwarded 0x206C reaction (client CompleteObjective @0x533f90
    /// FORCE-completes N and auto-starts N+1). MUST NOT send 0x2070/0x2071 — that is the player-action
    /// channel (NpcInteractHandler) and sending it here would double-advance. GenericVar1 = the OBJECTIVE id.
    /// Idempotent: a re-fired reaction cannot advance past the already-active objective.
    /// </summary>
    private bool HandleCompleteObjective(ClonedObjectBase activator)
    {
        var objectiveId = Template.GenericVar1;
        var character = GetCharacterFromActivator(activator);
        if (character == null || objectiveId <= 0)
            return true;

        var mission = AssetManager.Instance.GetMissionByObjectiveId(objectiveId);
        var objective = AssetManager.Instance.GetObjectiveById(objectiveId);
        if (mission == null || objective == null)
            return true;

        var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == mission.Id);
        if (quest == null)
            return true; // not granted server-side — 0x206C forward only

        // Idempotent guard: only advance when this objective is the active (or an earlier) one.
        if (quest.ActiveObjectiveSequence > objective.Sequence)
            return true;

        var hasNext = mission.Objectives.Values.Any(o => o.Sequence > objective.Sequence);
        if (hasNext)
        {
            quest.ActiveObjectiveSequence = mission.Objectives.Values
                .Where(o => o.Sequence > objective.Sequence)
                .Min(o => o.Sequence);
            Logger.WriteLog(LogType.Debug,
                "CompleteObjective reaction {0}: mission={1} obj={2} -> seq {3} (server mirror, no opcode)",
                Template.COID, mission.Id, objectiveId, quest.ActiveObjectiveSequence);
            MissionPersistence.Instance.OnQuestChanged(character, quest); // persist advance
        }
        else
        {
            quest.State = 1;
            if (!character.CompletedMissionIds.Contains(quest.MissionId))
                character.CompletedMissionIds.Add(quest.MissionId);
            character.CurrentQuests.Remove(quest);
            MissionPersistence.Instance.OnMissionCompleted(character.ObjectId.Coid, quest.MissionId); // persist completion
            Logger.WriteLog(LogType.Debug,
                "CompleteObjective reaction {0}: mission={1} obj={2} COMPLETED mission (server mirror, no opcode)",
                Template.COID, mission.Id, objectiveId);
        }

        return true;
    }

    /// <summary>
    /// Scripted mission failure (reaction type 72). Mirrors server state (removes the quest) ONLY; the client
    /// self-fails via the forwarded 0x206C reaction (client FailMission @0x52da30). MUST NOT send 0x20B2 —
    /// that is the player-action channel. GenericVar1 = mission id. Idempotent (no-op if not tracked).
    /// </summary>
    private bool HandleFailMission(ClonedObjectBase activator)
    {
        var missionId = Template.GenericVar1;
        var character = GetCharacterFromActivator(activator);
        if (character == null || missionId <= 0)
            return true;

        var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == missionId);
        if (quest != null)
        {
            character.CurrentQuests.Remove(quest);
            Logger.WriteLog(LogType.Debug,
                "FailMission reaction {0}: removed mission {1} for {2} (server mirror, no opcode)",
                Template.COID, missionId, character.Name);
        }

        return true;
    }

    private bool HandleGiveMissionDialog(ClonedObjectBase activator)
    {
        // GiveMissionDialog is handled via the GroupReactionCall packet (opcode 0x206C).
        // The client receives the reaction coid via GroupReactionCallPacket, looks up the 
        // ReactionTemplate in clonebase, and displays the mission dialog based on that data.
        //
        // NOTE: A separate MissionDialogPacket (opcode 0x206D) was previously sent here, but:
        // 1. 0x206D is the MissionDialog_Response opcode (client→server), NOT server→client
        // 2. The client's dispatcher ignores packets with opcode > 0x206C (except 0x804D)
        // 3. The GroupReactionCallPacket already sends the reaction coid which the client uses
        //
        // See MISSION_DIALOG_CLIENT_ANALYSIS.md for details on the packet structure analysis.
        
        var character = GetCharacterFromActivator(activator);
        if (character == null)
        {
            Logger.WriteLog(LogType.Debug, $"GiveMissionDialog reaction {Template.COID}: Could not get character from activator");
            return true;
        }

        // Log mission info for debugging
        if (Template.Missions.Count > 0)
        {
            Logger.WriteLog(LogType.Debug, $"GiveMissionDialog reaction {Template.COID}: Triggering dialog with {Template.Missions.Count} missions for character {character.Name}");
            foreach (var missionId in Template.Missions)
            {
                var mission = Managers.AssetManager.Instance.GetMission(missionId);
                if (mission != null)
                {
                    Logger.WriteLog(LogType.Debug, $"  - Mission {missionId}: '{mission.Name}' (Title: {mission.Title})");
                }
                else
                {
                    Logger.WriteLog(LogType.Debug, $"  - Mission {missionId}: (not found in AssetManager)");
                }
            }
        }
        else
        {
            Logger.WriteLog(LogType.Debug, $"GiveMissionDialog reaction {Template.COID}: No missions in template - client will use clonebase data");
        }

        // Return true to indicate the reaction triggered successfully.
        // The GroupReactionCallPacket with this reaction's coid will be sent by TriggerReactionsInternal.
        return true;
    }

    /// <summary>
    /// Create reaction (dispatcher case 2, ReactionType.Create=2): REVEALS pre-placed, hidden map objects
    /// by COID — it does NOT spawn a new object from a CBID. Verified via the full dispatcher decompile:
    /// the client's CVOGSectorMap_RevealHiddenObjectByCoid (FUN_004de550) looks up each COID in the
    /// reaction's Objects[] list, clears the object's hidden bit and activates it. The client already has
    /// these static objects (it loaded the full map), so the SERVER must only FORWARD the reaction (return
    /// true) and must NOT send a CreateObject — a duplicate crashes the client (AV in FUN_005b0ed0, the
    /// tunnel-explosion crash in v91). (The even earlier CBID-spawn approach invented new NPCs on the player.)
    /// Networked spawns from a CBID are a different reaction (dispatcher case 0x27), not this one.
    /// </summary>
    private bool HandleCreate(ClonedObjectBase activator)
    {
        var map = activator?.Map ?? Map;
        if (map == null || Template.Objects.Count == 0)
        {
            Logger.WriteLog(LogType.Debug,
                $"Create reaction {Template.COID}: no map or no Objects[] COIDs - forwarded to client only");
            return true;
        }

        foreach (var coid in Template.Objects)
        {
            if (coid <= 0)
                continue;

            var obj = map.GetLocalObject(coid) ?? map.GetObject(coid);

            // FORWARD-ONLY reveal: the client reveals its OWN pre-loaded copy of this static map object
            // when it receives the forwarded Create reaction (it loaded the full map locally). The server
            // must NOT send a CreateObject for it — that's a DUPLICATE the client crashes on (AV in
            // FUN_005b0ed0 at the tunnel explosion, v91). So we DO NOT CreateGhost here; we only log for
            // diagnostics and let the reaction forward (return true). v88's forward-only made the explosion
            // VFX work for exactly this reason; v91's CreateGhost was the regression.
            Logger.WriteLog(LogType.Debug,
                "Create reaction {0}: client-reveal coid={1} type={2} (forward-only, no server ghost)",
                Template.COID, coid, obj == null ? "(not in server map - client-only static)" : obj.GetType().Name);
        }

        return true;
    }

    /// <summary>
    /// MakeInvincible/MakeNotInvincbile (dispatcher cases 6/7): server-side toggle for scripted mission
    /// objects that start protected and become vulnerable once their objective goes active (RE'd
    /// 2026-07-06 via the "Malfunctioning Condenser" mission chain - reactions l1_setinvul_gen_h /
    /// l1_makevulnerable_condenser both target the SAME object coid via Template.Objects; there is only
    /// ONE condenser instance on the map, not two - it's a single object whose invincibility/faction
    /// change over the mission, previously untracked server-side so IsInvincible never matched the
    /// clonebase-flag-derived initial value). Still returns true so the existing 0x206C forward keeps
    /// the client's visual state in sync (unchanged behavior there).
    /// </summary>
    private bool HandleSetInvincible(ClonedObjectBase activator, bool invincible)
    {
        var map = activator?.Map ?? Map;
        if (map == null || Template.Objects.Count == 0)
            return true;

        foreach (var objectCoid in Template.Objects)
        {
            var obj = map.GetObjectByCoid(objectCoid);
            if (obj == null)
                continue;

            obj.SetInvincible(invincible);
            Logger.WriteLog(LogType.Debug,
                "{0} reaction {1}: set object {2} IsInvincible={3}",
                Template.ReactionType, Template.COID, objectCoid, invincible);
        }

        return true;
    }

    /// <summary>
    /// SetFactionFromVar (dispatcher case 0x16): reads the activating character's logic variable
    /// GenericVar1 (a per-character mutable Type-0 variable, e.g. "l0_faction_default" on the condenser
    /// mission - typically -1 until an earlier VariableSet reaction writes the real faction id into it)
    /// and applies it as the target object's own Faction. Still returns true for the existing 0x206C
    /// client forward.
    /// </summary>
    private bool HandleSetFactionFromVar(ClonedObjectBase activator)
    {
        var map = activator?.Map ?? Map;
        if (map == null || Template.Objects.Count == 0)
            return true;

        var character = GetCharacterFromActivator(activator);
        var store = character?.EnsureLogicVariables();
        if (store == null)
            return true;

        var faction = (int)store.Get(Template.GenericVar1);

        foreach (var objectCoid in Template.Objects)
        {
            var obj = map.GetObjectByCoid(objectCoid);
            if (obj == null)
                continue;

            obj.Faction = faction;
            Logger.WriteLog(LogType.Debug,
                "SetFactionFromVar reaction {0}: set object {1} Faction={2} (from var[{3}])",
                Template.COID, objectCoid, faction, Template.GenericVar1);
        }

        return true;
    }

    private bool HandleDelete(ClonedObjectBase activator)
    {
        var map = activator.Map;
        if (map == null)
        {
            Logger.WriteLog(LogType.Debug, $"Delete reaction {Template.COID}: Activator has no map");
            return true;
        }

        if (Template.ActOnActivator)
        {
            // Delete the activator itself
            Logger.WriteLog(LogType.Debug, $"Delete reaction {Template.COID}: Removing activator {activator.ObjectId.Coid} from map");
            activator.SetMap(null);
        }
        else
        {
            // The client's real ReactionType.Delete (dispatcher case 3) runs CVOGSectorMap_HandleCollisionEnter
            // on its OWN local copy of each object (verified @0x4db8b0): it clears state bits, runs the object's
            // collision-enter handler, re-inserts it in the sector hash. It does NOT expect a DestroyObject packet.
            // The old unconditional DestroyObject here was a hacky stand-in (earlier-agent band-aid: "the reaction
            // call alone may not clear" gate pieces) and it corrupted the client heap on batch deletes — the
            // airlock-exit AV fired ~14 DestroyObjects for client-local statics the client never received via
            // CreateObject. So DROP it; the forwarded reaction (return true) drives the client. We still drop the
            // server's own copy for state consistency.
            foreach (var objectCoid in Template.Objects)
            {
                var obj = map.GetObjectByCoid(objectCoid);
                if (obj != null)
                {
                    Logger.WriteLog(LogType.Debug, $"Delete reaction {Template.COID}: removing server copy of object {objectCoid} (client clears its own via the forwarded reaction)");
                    obj.SetMap(null);
                }
            }
        }
        return true;
    }

    private void HandleActivateCascade(ClonedObjectBase activator)
    {
        var map = activator?.Map;
        if (map == null)
            return;

        // "Activate &lt;object&gt;" where the object is a trigger = fire that trigger's reactions
        // (server-side cascade). The 0x206C pass-through alone doesn't run them on the client, so
        // e.g. a gate's physics-remover trigger never deletes its collision box without this.
        foreach (var objectCoid in Template.Objects)
        {
            if (map.Triggers.TryGetValue(new TFID(objectCoid, false), out var trigger)
                && trigger.Template.Reactions.Count > 0)
            {
                Logger.WriteLog(LogType.Debug,
                    $"Activate reaction {Template.COID}: cascading trigger {objectCoid} reactions=[{string.Join(",", trigger.Template.Reactions)}]" +
                    (trigger.Template.ActivateDelay > 0f ? $" (deferred {trigger.Template.ActivateDelay}s)" : ""));
                TriggerManager.Instance.FireTriggerReactions(activator, trigger);
                continue;
            }

            // "Activate <SpawnPoint>": instantiate the point's (template-vehicle) slot. The client's
            // CVOGSpawnPoint::CreateAIList spawns on Activate; AutoCore previously only cascaded to Triggers, so a
            // template-vehicle spawn (Final Exam 14142 Activate[14138] -> Gunny's car #580) was a silent no-op.
            if (map.GetObjectByCoid(objectCoid) is SpawnPoint spawnPoint)
            {
                Logger.WriteLog(LogType.Debug,
                    $"Activate reaction {Template.COID}: activating spawn point {objectCoid} template slot");
                spawnPoint.SpawnTemplateSlot();
            }
        }
    }

    private bool HandleVariableSet(ClonedObjectBase activator)
    {
        var character = activator?.GetAsCharacter() ?? activator?.GetSuperCharacter(false);
        var store = character?.EnsureLogicVariables();
        if (store == null)
            return true;

        // VariableSet: var[target] = var[source]. GhidraMCP: target = GenericVar1, source = GenericVar3.
        // (VariableSetRandom is routed here too as a placeholder until random ranges are modeled — not
        // used by the tutorial gates.)
        var value = store.Get(Template.GenericVar3);
        store.Set(Template.GenericVar1, value);
        Logger.WriteLog(LogType.Debug,
            $"VariableSet reaction {Template.COID}: var[{Template.GenericVar1}] = var[{Template.GenericVar3}] = {value}");

        // Notify "remote" logic triggers watching this variable (e.g. gate 2's door, which fires when
        // door1_hasopened flips to 1).
        TriggerManager.Instance.OnVariableChanged(activator, Template.GenericVar1);
        return true;
    }

    private bool HandleMarkRepairStation(ClonedObjectBase activator)
    {
        // GenericVar1 is a station key (often small), not a map object COID.
        // Pad pose: linked Objects → nearby graphics → trigger (Y-safe) → activator.
        var character = GetCharacterFromActivator(activator);
        if (character == null)
        {
            Logger.WriteLog(LogType.Debug, $"MarkRepairStation reaction {Template.COID}: Could not get character from activator");
            return true;
        }

        var map = activator.Map ?? character.Map;
        var mapId = map?.ContinentId ?? character.LastTownId;
        var stationId = Template.GenericVar1 != 0 ? Template.GenericVar1 : Template.COID;

        // Activator is always non-null from TriggerIfPossible; pose resolve always succeeds.
        ResolveRepairStationPose(map, activator, out var posePos, out var poseRot, out var poseSource);
        character.SetLastRepairStation(stationId, mapId, posePos, poseRot);

        Logger.WriteLog(LogType.Network,
            $"MarkRepairStation reaction {Template.COID}: character {character.ObjectId.Coid} stationId={stationId} mapId={mapId} objects={Template.Objects.Count} pose={posePos} via {poseSource}");

        return true;
    }

    private void ResolveRepairStationPose(
        SectorMap map,
        ClonedObjectBase activator,
        out Vector3 posePos,
        out Quaternion poseRot,
        out string poseSource)
    {
        var reactionCoid = ObjectId.Coid != 0 ? ObjectId.Coid : Template.COID;
        var groundY = activator.Position.Y;

        if (map != null && TryResolveLinkedPadPose(map, out posePos, out poseRot, out var linkedCoid))
        {
            posePos = ApplyGroundYSafety(posePos, groundY);
            poseSource = $"linked-pad:{linkedCoid}";
            return;
        }

        var firingTrigger = map != null ? FindTriggerForReaction(map, reactionCoid, activator) : null;

        if (map != null && firingTrigger != null &&
            TryFindNearbyPadGraphics(map, firingTrigger, out posePos, out poseRot, out var nearbyCoid))
        {
            posePos = ApplyGroundYSafety(posePos, groundY);
            poseSource = $"nearby-pad:{nearbyCoid}";
            return;
        }

        if (firingTrigger != null)
        {
            posePos = ApplyGroundYSafety(firingTrigger.Position, groundY);
            poseRot = firingTrigger.Rotation;
            poseSource = $"trigger:{firingTrigger.ObjectId.Coid}";
            return;
        }

        if (Position.X != 0f || Position.Y != 0f || Position.Z != 0f)
        {
            posePos = ApplyGroundYSafety(Position, groundY);
            poseRot = Rotation;
            poseSource = "reaction";
            return;
        }

        posePos = activator.Position;
        poseRot = activator.Rotation;
        poseSource = "activator";
    }

    private bool TryResolveLinkedPadPose(
        SectorMap map,
        out Vector3 posePos,
        out Quaternion poseRot,
        out long objectCoid)
    {
        posePos = default;
        poseRot = Quaternion.Default;
        objectCoid = 0;

        foreach (var coid in Template.Objects)
        {
            var linked = map.GetObjectByCoid(coid);
            if (linked != null && linked is not Trigger && linked is not Reaction)
            {
                posePos = linked.Position;
                poseRot = linked.Rotation;
                objectCoid = coid;
                return true;
            }

            if (map.MapData?.Templates != null &&
                map.MapData.Templates.TryGetValue(coid, out var template) &&
                template is GraphicsObjectTemplate graphics &&
                template is not TriggerTemplate &&
                template is not SpawnPointTemplate)
            {
                posePos = graphics.Location.ToVector3();
                poseRot = graphics.Rotation;
                objectCoid = coid;
                return true;
            }
        }

        return false;
    }

    private Trigger FindTriggerForReaction(SectorMap map, long reactionCoid, ClonedObjectBase activator)
    {
        Trigger bestInRange = null;
        Trigger bestAny = null;

        foreach (var trigger in map.Triggers.Values)
        {
            if (trigger.Template?.Reactions == null)
                continue;

            var listsThis = false;
            foreach (var listed in trigger.Template.Reactions)
            {
                if (listed == reactionCoid || listed == Template.COID)
                {
                    listsThis = true;
                    break;
                }
            }

            if (!listsThis)
                continue;

            bestAny ??= trigger;

            var range = trigger.Scale > 0f ? trigger.Scale : 1f;
            if (activator.Position.DistSq(trigger.Position) <= range * range)
            {
                bestInRange = trigger;
                break;
            }
        }

        return bestInRange ?? bestAny;
    }

    private static bool TryFindNearbyPadGraphics(
        SectorMap map,
        Trigger trigger,
        out Vector3 posePos,
        out Quaternion poseRot,
        out long objectCoid)
    {
        posePos = default;
        poseRot = Quaternion.Default;
        objectCoid = 0;

        var searchRadius = Math.Max(trigger.Scale * 2f, 25f);
        var searchRadiusSq = searchRadius * searchRadius;
        var origin = trigger.Position;

        ClonedObjectBase best = null;
        var bestDistSq = float.MaxValue;

        foreach (var obj in map.Objects.Values)
        {
            if (obj is null or Trigger or Reaction or SpawnPoint or Vehicle or Character or Creature)
                continue;

            var distSq = obj.Position.DistSq(origin);
            if (distSq > searchRadiusSq)
                continue;

            var score = distSq;
            if (obj.Position.Y + 0.5f < origin.Y)
                score += 1000f;

            if (score < bestDistSq)
            {
                bestDistSq = score;
                best = obj;
            }
        }

        if (best == null && map.MapData?.Templates != null)
        {
            GraphicsObjectTemplate bestTmpl = null;
            var bestTmplDistSq = float.MaxValue;
            long bestTmplCoid = 0;

            foreach (var kvp in map.MapData.Templates)
            {
                if (kvp.Value is not GraphicsObjectTemplate graphics)
                    continue;
                if (kvp.Value is TriggerTemplate or SpawnPointTemplate)
                    continue;

                var loc = graphics.Location.ToVector3();
                var distSq = loc.DistSq(origin);
                if (distSq > searchRadiusSq)
                    continue;

                var score = distSq;
                if (loc.Y + 0.5f < origin.Y)
                    score += 1000f;

                if (score < bestTmplDistSq)
                {
                    bestTmplDistSq = score;
                    bestTmpl = graphics;
                    bestTmplCoid = kvp.Key;
                }
            }

            if (bestTmpl != null)
            {
                posePos = bestTmpl.Location.ToVector3();
                poseRot = bestTmpl.Rotation;
                objectCoid = bestTmplCoid;
                return true;
            }
        }

        if (best == null)
            return false;

        posePos = best.Position;
        poseRot = best.Rotation;
        objectCoid = best.ObjectId.Coid;
        return true;
    }

    private static Vector3 ApplyGroundYSafety(Vector3 pose, float groundY)
    {
        if (pose.Y < groundY - 2f)
            return new Vector3(pose.X, groundY, pose.Z);

        return pose;
    }


    private Character GetCharacterFromActivator(ClonedObjectBase activator)
    {
        // In Auto Assault, players are usually in vehicles, so we need to get the character from the vehicle
        return activator.GetAsCharacter() ?? activator.GetSuperCharacter(false);
    }

    private bool HandleUnlockContObj(ClonedObjectBase activator)
    {
        // R4: UnlockContObj(GenericVar1 = CONTINENT id) unlocks that continent's zone-exit GATE. Client path
        // (Ghidra-verified): CVOGCharacter::UnlockContinentObject @0x00531c80 inserts the continent into the
        // char continent hash -> BuildExitDecals @0x004d1d00 swaps the locked/unlocked exit decal. We wire into
        // the exploration system (mark unlocked + persist + send the deterministic 0x205B UnlockRegion). The
        // reaction's own client forward is inert (client AddDefaultReactionPacket is an empty stub).
        // (GenericVar1 was previously mis-read as an objectiveId + mission lookup — it is a continent id.)
        var continentId = Template.GenericVar1;
        var character = GetCharacterFromActivator(activator);
        Logger.WriteLog(LogType.Debug,
            "UnlockContObj reaction {0}: continent={1} char={2}", Template.COID, continentId, character?.Name);

        if (character != null)
            Managers.ExplorationManager.Instance.UnlockContinent(character, continentId);

        return true;
    }

    private bool HandleRelockContObj(ClonedObjectBase activator)
    {
        // R4: inverse of UnlockContObj — relock the continent's zone-exit gate (client RelockContinentObject
        // @0x0052a1b0 via 0x205B flag=0) and remove the per-character unlock + its DB row.
        var continentId = Template.GenericVar1;
        var character = GetCharacterFromActivator(activator);
        Logger.WriteLog(LogType.Debug,
            "RelockContObj reaction {0}: continent={1} char={2}", Template.COID, continentId, character?.Name);

        if (character != null)
            Managers.ExplorationManager.Instance.RelockContinent(character, continentId);

        return true;
    }

    private bool HandleSetActiveObjective(ClonedObjectBase activator)
    {
        // SetActiveObjective sets the current active objective for the mission
        // GenericVar1 contains the objective index to set as active
        var character = GetCharacterFromActivator(activator);
        var objectiveId = Template.GenericVar1;

        // Look up which mission this objective belongs to
        var mission = Managers.AssetManager.Instance.GetMissionByObjectiveId(objectiveId);
        if (mission != null)
        {
            Logger.WriteLog(LogType.Debug, $"SetActiveObjective reaction {Template.COID}: ObjectiveID={objectiveId} belongs to Mission {mission.Id} '{mission.Name}' (Title: {mission.Title})");
        }
        else
        {
            Logger.WriteLog(LogType.Debug, $"SetActiveObjective reaction {Template.COID}: ObjectiveID={objectiveId} - no mission found containing this objective");
        }

        Logger.WriteLog(LogType.Debug, $"SetActiveObjective reaction {Template.COID}: ObjectiveID={objectiveId}, GenericVar3={Template.GenericVar3}, ObjectiveIDCheck={Template.ObjectiveIDCheck}");

        if (character != null)
        {
            Logger.WriteLog(LogType.Debug, $"SetActiveObjective reaction {Template.COID}: Setting active objective to {objectiveId} for character {character.Name}");

            if (mission != null)
            {
                var objective = AssetManager.Instance.GetObjectiveById(objectiveId);
                if (objective != null)
                {
                    var quest = character.CurrentQuests.FirstOrDefault(q => q.MissionId == mission.Id);
                    if (quest == null)
                    {
                        Logger.WriteLog(LogType.Debug,
                            "SetActiveObjective reaction {0}: mission {1} not granted yet — 0x206C only, no server track",
                            Template.COID,
                            mission.Id);
                    }
                    else
                    {
                        quest.ActiveObjectiveSequence = objective.Sequence;
                    }
                }
            }
        }
        return true;
    }

    private bool HandleTransferMap(ClonedObjectBase activator)
    {
        var character = GetCharacterFromActivator(activator);
        if (character == null)
        {
            Logger.WriteLog(LogType.Debug, $"TransferMap reaction {Template.COID}: Could not get character from activator");
            return true;
        }

        var mapTransferType = Template.MapTransfer;
        var mapTransferData = Template.MapTransferData;

        Logger.WriteLog(LogType.Debug, $"TransferMap reaction {Template.COID}: Type={mapTransferType}, Data={mapTransferData} for character {character.Name} (curMap={character.Map?.ContinentId})");

        switch (mapTransferType)
        {
            case Constants.MapTransferType.ContinentObject:
                // MapTransferData is the continent/map ID to transfer to
                MapManager.Instance.TransferCharacterToMap(character, mapTransferData);
                break;

            case Constants.MapTransferType.Highway:
            case Constants.MapTransferType.Random:
            case Constants.MapTransferType.Mission:
            case Constants.MapTransferType.GMTest:
            case Constants.MapTransferType.RepairStation:
            case Constants.MapTransferType.Death:
            case Constants.MapTransferType.Warp:
            case Constants.MapTransferType.Arean:
                Logger.WriteLog(LogType.Debug, $"TransferMap reaction {Template.COID}: MapTransferType {mapTransferType} not yet implemented, attempting ContinentObject transfer to map {mapTransferData}");
                MapManager.Instance.TransferCharacterToMap(character, mapTransferData);
                break;

            default:
                // Unknown type - treat as ContinentObject transfer (type value may be garbage/uninitialized in map data)
                Logger.WriteLog(LogType.Debug, $"TransferMap reaction {Template.COID}: Unknown MapTransferType {(byte)mapTransferType}, treating as ContinentObject transfer to map {mapTransferData}");
                MapManager.Instance.TransferCharacterToMap(character, mapTransferData);
                break;
        }

        return true;
    }

    /// <summary>
    /// RollFromLootTable (dispatcher case 0x51, client name "SpawnLoot"): GenericVar1 is a tLootTable id
    /// (RE-confirmed via real map data - the only instance found, "BiomekOperative_droploot", has
    /// gv1=8 = tLootTable 8 "R1-R2 Vehicle Boss"). This is how boss-tier VEHICLES get a proper loot
    /// table despite lacking CreatureSpecific.LootTableId (Vehicles aren't Creatures, so they don't
    /// get the automatic Creature.OnDeath loot roll) - the map author wires this reaction into the
    /// boss's death/proximity trigger chain instead. Shares the exact same tLootTable roll used by
    /// ordinary creature kills (LootManager.GenerateLootFromTable), just triggered via the reaction
    /// graph and delivered to the activating character rather than a killer resolved from Murderer.
    /// </summary>
    private bool HandleRollFromLootTable(ClonedObjectBase activator)
    {
        var lootTableId = Template.GenericVar1;
        var character = GetCharacterFromActivator(activator);
        if (character == null)
        {
            Logger.WriteLog(LogType.Debug, $"RollFromLootTable reaction {Template.COID}: no character from activator, loot table {lootTableId} not rolled");
            return true;
        }

        var lootItems = LootManager.Instance.GenerateLootFromTable(lootTableId, character.Level, Template.COID);
        if (lootItems.Count == 0)
            return true;

        var random = new System.Random();
        foreach (var cbid in lootItems)
        {
            if (LootManager.Instance.RequiresAutoLoot(cbid))
            {
                LootManager.Instance.AutoLootItem(cbid, character);
            }
            else
            {
                var angle = (float)(random.NextDouble() * 2.0 * System.Math.PI);
                var distance = 1.0f + (float)(random.NextDouble() * 1.0);
                var lootPosition = new Vector3(
                    activator.Position.X + (float)System.Math.Cos(angle) * distance,
                    activator.Position.Y,
                    activator.Position.Z + (float)System.Math.Sin(angle) * distance);
                LootManager.Instance.SpawnLootItem(cbid, lootPosition, activator.Rotation, activator.Map);
            }
        }

        Logger.WriteLog(LogType.Debug,
            "RollFromLootTable reaction {0}: delivered {1} item(s) from loot table {2} to {3}",
            Template.COID, lootItems.Count, lootTableId, character.Name);
        return true;
    }

    private bool HandleResetTrigger(ClonedObjectBase activator)
    {
        // ResetTrigger allows triggers to fire again for the activator
        // The Objects list contains trigger coids to reset
        // If ActOnActivator is true or Objects is empty, we reset based on GenericVar1 which may contain a trigger coid
        
        var objectCoid = activator.ObjectId.Coid;

        if (Template.Objects.Count > 0)
        {
            // Reset specific triggers listed in Objects
            foreach (var triggerCoid in Template.Objects)
            {
                Logger.WriteLog(LogType.Debug, $"ResetTrigger reaction {Template.COID}: Resetting trigger {triggerCoid} for object {objectCoid}");
                TriggerManager.Instance.ResetTriggerFor(objectCoid, triggerCoid);
            }
        }
        else if (Template.GenericVar1 != 0)
        {
            // Reset the trigger specified by GenericVar1
            Logger.WriteLog(LogType.Debug, $"ResetTrigger reaction {Template.COID}: Resetting trigger {Template.GenericVar1} for object {objectCoid}");
            TriggerManager.Instance.ResetTriggerFor(objectCoid, Template.GenericVar1);
        }
        else
        {
            Logger.WriteLog(LogType.Debug, $"ResetTrigger reaction {Template.COID}: No triggers specified to reset");
        }

        return true;
    }

    public override int GetCurrentHP() => 1;
    public override int GetMaximumHP() => 1;
    public override int GetBareTeamFaction() => Faction;
}
