using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace AutoCore.Game.Entities;

using AutoCore.Database.Char;
using AutoCore.Database.Char.Models;
using AutoCore.Game.Map;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Game.TNL.Ghost;

public class Character : Creature
{
    private const int TutorialContinentId = 707;
    // wad.xml map 707 areas 1–6; bit N = explored area id N.
    private const uint TutorialContinentExploredBits = (1u << 1) | (1u << 2) | (1u << 3)
        | (1u << 4) | (1u << 5) | (1u << 6);

    #region Properties
    #region Database Character Data
    private CharacterData DBData { get; set; }
    public uint AccountId => DBData.AccountId;
    public string Name => DBData.Name;
    public long ActiveVehicleCoid => DBData.ActiveVehicleCoid ?? -1;
    public int BodyId => DBData.BodyId;
    public int HeadId => DBData.HeadId;
    public int HeadDetail1 => DBData.HeadDetail1;
    public int HeadDetail2 => DBData.HeadDetail2;
    public int HairId => DBData.HairId;
    public int HelmetId => DBData.HelmetId;
    public int AccessoryId1 => DBData.HeadDetail1;
    public int AccessoryId2 => DBData.HeadDetail2;
    public int EyesId => DBData.EyesId;
    public int MouthId => DBData.MouthId;
    public uint PrimaryColor => DBData.PrimaryColor;
    public uint SecondaryColor => DBData.SecondaryColor;
    public uint EyesColor => DBData.EyesColor;
    public uint HairColor => DBData.HairColor;
    public uint SkinColor => DBData.SkinColor;
    public uint SpecialityColor => DBData.SpecialityColor;
    public float ScaleOffset => DBData.ScaleOffset;
    public int LastTownId => DBData.LastTownId;
    public int LastStationMapId => DBData.LastStationMapId;
    public int LastStationId => DBData.LastStationId;
    public new byte Level => DBData.Level;

    /// <summary>Persistent stat block (attributes, currency, xp, mana). Loaded/created in LoadFromDB.</summary>
    public CharacterStats Stats { get; private set; }
    #endregion

    public override byte GetLevel() => Level;

    #region Database Clan Data
    private ClanMember ClanMemberDBData { get; set; }
    public string ClanName => ClanMemberDBData?.Clan?.Name;
    public int ClanId => ClanMemberDBData?.ClanId ?? -1;
    public int ClanRank => ClanMemberDBData?.Rank ?? -1;
    #endregion

    public byte GMLevel { get; set; }
    public TNLConnection OwningConnection { get; private set; }
    public Vehicle CurrentVehicle { get; private set; }

    // Mission tracking
    public List<CharacterQuest> CurrentQuests { get; } = new();
    public HashSet<int> CompletedMissionIds { get; } = new();

    // Channeling (server-side progress bar for UseItem objectives with ProgressTime > 0, opcode 0x20AF).
    // RE-verified (2026-07-06): client dispatcher FUN_0080be70 case 1 (FUN_007fd850) starts the bar from
    // an objective CBID + requirement index; ProgressTime is consumed directly as seconds (no unit
    // conversion observed in the bar-setup call, FUN_007fb690). Ended either by time elapsing (advance
    // the objective normally) or by NpcInteractHandler/TNLConnection cancelling it (movement, new
    // interaction) which sends SubAction=0 (client shows the requirement's interrupt text + hides the bar).
    public int ChannelingMissionId { get; private set; }
    public byte ChannelingSequence { get; private set; }
    public long ChannelingEndDueMs { get; private set; }
    public Vector3 ChannelingStartPosition { get; private set; }
    public bool IsChanneling => ChannelingEndDueMs > 0;

    public void StartChanneling(int missionId, byte sequence, float progressTimeSeconds, Vector3 startPosition)
    {
        ChannelingMissionId = missionId;
        ChannelingSequence = sequence;
        ChannelingEndDueMs = Environment.TickCount64 + (long)(progressTimeSeconds * 1000f);
        ChannelingStartPosition = startPosition;
    }

    public void CancelChanneling()
    {
        ChannelingMissionId = 0;
        ChannelingSequence = 0;
        ChannelingEndDueMs = 0;
    }

    /// <summary>
    /// Per-character runtime logic-variable store for the current map (drives trigger conditions).
    /// Lazily (re)created when the character's map changes.
    /// </summary>
    public LogicVariableStore LogicVariables { get; private set; }

    public LogicVariableStore EnsureLogicVariables()
    {
        if (Map == null)
            return null;

        if (LogicVariables == null || LogicVariables.Map != Map)
            LogicVariables = new LogicVariableStore(Map, this);

        return LogicVariables;
    }

    /// <summary>
    /// Set when server has dispatched tutorial GiveMission (0x206C) to this character.
    /// Survives per-map ScheduleMissionSync resets; prevents duplicate client grants on re-entry.
    /// </summary>
    public bool TutorialGiveMissionDispatched { get; set; }
    #endregion

    public Character()
    {
        // Do NOT pre-seed mission 554 here. Client CVOGCharacter_IsMissionLoaded / GiveMission
        // duplicate guard rejects GiveMission if extended packet already carried the quest blob.
        // Tutorial grant comes from PerPlayerLoadTrigger -> reaction 14137 (0x206C).
    }

    public void SetOwningConnection(TNLConnection owningConnection)
    {
        OwningConnection = owningConnection;
    }

    public override Character GetAsCharacter() => this;
    public override Character GetSuperCharacter(bool includeSummons) => this;

    public override bool LoadFromDB(CharContext context, long coid, bool isInCharacterSelection = false)
    {
        SetCoid(coid, true);

        DBData = context.Characters.Include(c => c.SimpleObjectBase).FirstOrDefault(c => c.Coid == coid);
        if (DBData == null)
            return false;

        AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Network, $"Character.LoadFromDB: Loaded character Coid {coid}, Name from DB: '{DBData.Name}' (Length: {DBData.Name?.Length ?? 0})");

        LoadCloneBase(DBData.SimpleObjectBase.CBID);

        ClanMemberDBData = context.ClanMembers.Include(cm => cm.Clan).FirstOrDefault(cm => cm.CharacterCoid == coid);

        Stats = context.CharacterStats.FirstOrDefault(s => s.CharacterCoid == coid);
        if (Stats == null)
        {
            Stats = new CharacterStats { CharacterCoid = coid };
            context.CharacterStats.Add(Stats);
            context.SaveChanges();
        }

        Position = new(DBData.PositionX, DBData.PositionY, DBData.PositionZ);
        Rotation = new(DBData.RotationX, DBData.RotationY, DBData.RotationZ, DBData.RotationW);

        HP = MaxHP = CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;
        Faction = CloneBaseObject.SimpleObjectSpecific.Faction;
        TeamFaction = CloneBaseObject.SimpleObjectSpecific.Faction;

        // TODO: set up stuff, fields, baseclasses, etc

        return true;
    }

    /// <summary>Set and persist the character level (stored on the character row, not the stat block).</summary>
    public void SetLevel(byte level)
    {
        DBData.Level = level;

        using var context = new CharContext();
        var row = context.Characters.FirstOrDefault(c => c.Coid == DBData.Coid);
        if (row != null)
        {
            row.Level = level;
            context.SaveChanges();
        }
    }

    /// <summary>
    /// Build a FULL <see cref="CharacterLevelPacket"/> (0x2017) snapshot from the persistent stat block.
    /// Always send this rather than a partial packet so one field never clobbers the others.
    /// </summary>
    public CharacterLevelPacket BuildStatsPacket() => new CharacterLevelPacket
    {
        CharacterId = ObjectId,
        Level = Level,
        Currency = Stats.Currency,
        Experience = Stats.Experience,
        CurrentMana = Stats.CurrentMana,
        MaxMana = Stats.MaxMana,
        AttributeTech = Stats.AttributeTech,
        AttributeCombat = Stats.AttributeCombat,
        AttributeTheory = Stats.AttributeTheory,
        AttributePerception = Stats.AttributePerception,
        AttributePoints = Stats.AttributePoints,
        SkillPoints = Stats.SkillPoints,
        ResearchPoints = Stats.ResearchPoints,
    };

    /// <summary>Persist the in-memory <see cref="Stats"/> block back to the database.</summary>
    public void SaveStats()
    {
        if (Stats == null)
            return;

        using var context = new CharContext();
        context.CharacterStats.Update(Stats);
        context.SaveChanges();
    }

    public bool LoadCurrentVehicle(CharContext context, bool isInCharacterSelection = false)
    {
        CurrentVehicle = new();
        CurrentVehicle.SetOwner(this);

        var loaded = CurrentVehicle.LoadFromDB(context, ActiveVehicleCoid, isInCharacterSelection);

        // Vehicle.cs never sets its own Faction/TeamFaction from clonebase data (a vehicle's "faction"
        // isn't a meaningful concept of its own -- it should just match its driver's). Without this,
        // Vehicle.Faction stays at its class default (0) while the character's is set from clonebase
        // data above, so a nonzero character faction makes IsHostileFireTarget's `obj.Faction != Faction`
        // check treat the player's OWN character as a hostile cone-fire target (confirmed live 2026-07-07:
        // "Dest Criticals Dest for 1 Damage" -> character destroyed by its own weapon fire, which then
        // broke NPC interaction until relog). See memory character-self-damage-bug.md.
        if (loaded)
            CurrentVehicle.Faction = Faction;

        return loaded;
    }

    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostCharacter();
        Ghost.SetParent(this);
    }

    public override void WriteToPacket(CreateSimpleObjectPacket packet)
    {
        base.WriteToPacket(packet);

        if (packet is CreateCharacterPacket charPacket)
        {
            charPacket.CurrentVehicleCoid = DBData.ActiveVehicleCoid ?? -1L;
            charPacket.CurrentTrailerCoid = -1L; // TODO
            charPacket.HeadId = HeadId;
            charPacket.BodyId = BodyId;
            charPacket.AccessoryId1 = DBData.HeadDetail1;
            charPacket.AccessoryId2 = DBData.HeadDetail2;
            charPacket.HairId = DBData.HairId;
            charPacket.MouthId = DBData.MouthId;
            charPacket.EyesId = DBData.EyesId;
            charPacket.HelmetId = DBData.HelmetId;
            charPacket.PrimaryColor = DBData.PrimaryColor;
            charPacket.SecondaryColor = DBData.SecondaryColor;
            charPacket.EyesColor = DBData.EyesColor;
            charPacket.HairColor = DBData.HairColor;
            charPacket.SkinColor = DBData.SkinColor;
            charPacket.SpecialityColor = DBData.SpecialityColor;
            charPacket.LastTownId = DBData.LastTownId;
            charPacket.LastStationMapId = DBData.LastStationMapId;
            charPacket.Level = DBData.Level;
            // fp4u baseline: mounted on open (non-town) maps, on-foot in towns. The prior
            // `ContinentId != 707` override forced an on-foot (human) spawn on the tutorial map
            // -> human->car flash. It was a failed "UsingVehicle=true skips the local-char link"
            // theory; live-debug confirmed UsingVehicle does NOT affect client+0xE98. Reverted.
            charPacket.UsingVehicle = Map != null
                && !Map.MapData.ContinentObject.IsTown;
            charPacket.UsingTrailer = false;
            charPacket.IsPosessingCreature = false;
            charPacket.GMLevel = GMLevel;
            charPacket.ServerTime = Environment.TickCount; // TODO
            charPacket.Name = Name;
            charPacket.ClanName = ClanMemberDBData?.Clan?.Name ?? "";
            charPacket.CharacterScaleOffset = DBData.ScaleOffset;
            
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Network, $"Character.WriteToPacket: Writing Name='{charPacket.Name}' (Length: {charPacket.Name?.Length ?? 0}), Level={charPacket.Level}");
        }

        if (packet is CreateCharacterExtendedPacket extendedCharPacket)
        {
            extendedCharPacket.CompletedQuestIds = CompletedMissionIds.ToList();
            extendedCharPacket.NumCompletedQuests = extendedCharPacket.CompletedQuestIds.Count;
            extendedCharPacket.NumCurrentQuests = CurrentQuests.Count;
            extendedCharPacket.CurrentQuests = CurrentQuests.ToList();
            extendedCharPacket.NumAchievements = 0;
            extendedCharPacket.NumDisciplines = 0;
            extendedCharPacket.NumSkills = 0;

            // Ghidra FUN_008146b0 (0x2016): ContinentUnlocked -> FUN_00520890/FUN_005208c0.
            // All-zero bits made FUN_00946c00 type-0x20 "You discovered %s!" fire on Rogers X (0x2072).
            if (Map?.ContinentId == TutorialContinentId)
            {
                extendedCharPacket.ContinentUnlocked[0] = new CharacterExploration
                {
                    ContinentId = TutorialContinentId,
                    ExploredBits = TutorialContinentExploredBits
                };
            }

            // Load FirstTimeFlags from Account
            if (OwningConnection?.Account != null)
            {
                extendedCharPacket.FirstTimeFlags[0] = OwningConnection.Account.FirstFlags1;
                extendedCharPacket.FirstTimeFlags[1] = OwningConnection.Account.FirstFlags2;
                extendedCharPacket.FirstTimeFlags[2] = OwningConnection.Account.FirstFlags3;
                extendedCharPacket.FirstTimeFlags[3] = OwningConnection.Account.FirstFlags4;

                // #region agent log
                try { var logData = new { location = "Character.cs:171", message = "Populated FirstTimeFlags from Account", data = new { accountId = OwningConnection.Account.Id, FirstFlags1 = OwningConnection.Account.FirstFlags1, FirstFlags2 = OwningConnection.Account.FirstFlags2, FirstFlags3 = OwningConnection.Account.FirstFlags3, FirstFlags4 = OwningConnection.Account.FirstFlags4 }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "F" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
                // #endregion
            }
            else
            {
                // #region agent log
                try { var logData = new { location = "Character.cs:179", message = "OwningConnection or Account is null, FirstTimeFlags will be zeros", data = new { hasOwningConnection = OwningConnection != null, hasAccount = OwningConnection?.Account != null }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "F" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
                // #endregion
            }

            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Debug,
                $"Character.WriteToPacket: Extended char quests={extendedCharPacket.NumCurrentQuests}");
        }
    }

    public void EnterMap(SectorMap map, Vector3? position = null)
    {
        position ??= map.MapData.EntryPoint.ToVector3();

        DBData.LastTownId = map.ContinentId;

        Position = position.Value;
        Rotation = Quaternion.Default;

        DBData.PositionX = Position.X;
        DBData.PositionY = Position.Y;
        DBData.PositionZ = Position.Z;
        DBData.RotationX = Rotation.X;
        DBData.RotationY = Rotation.Y;
        DBData.RotationZ = Rotation.Z;
        DBData.RotationW = Rotation.W;

        CurrentVehicle.EnterMap(map, position);

        // TODO: save? new DB system? how to do it properly?
    }
}
