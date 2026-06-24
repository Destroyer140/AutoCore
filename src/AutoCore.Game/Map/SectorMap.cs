namespace AutoCore.Game.Map;

using System.IO;
using System.Text;
using AutoCore.Database.World.Models;
using AutoCore.Game.CloneBases;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Utils;

public class SectorMap
{
    public int ContinentId { get; }
    public long LocalCoidCounter { get; set; }
    public MapData MapData { get; private set; }
    public ContinentObject ContinentObject => MapData.ContinentObject;
    public Dictionary<TFID, ClonedObjectBase> Objects { get; } = new();
    public Dictionary<TFID, Trigger> Triggers { get; } = new();
    public Dictionary<TFID, Reaction> Reactions { get; } = new();

    public SectorMap(int continentId)
    {
        ContinentId = continentId;

        MapData = AssetManager.Instance.GetMapData(ContinentId);
        LocalCoidCounter = MapData.HighestCoid + 1;

        InitializeLocalObjects();
    }

    private void InitializeLocalObjects()
    {
        // TODO: some objects are only needed on Sector? Global? Both?

        foreach (var template in MapData.Templates)
        {
            var obj = template.Value.Create();
            if (obj == null)
                continue;

            obj.LoadCloneBase(template.Value.CBID);
            obj.SetCoid(template.Value.COID, false);
            obj.Faction = template.Value.Faction;
            obj.Layer = template.Value.Layer;
            obj.SetMap(this);

            // TODO: do we need ghosts of local objects at all?
            if (template.Value is GraphicsObjectTemplate)
            {
                // TODO: most likely not all object will need a ghost!
                //obj.CreateGhost();
            }

            if (obj is SpawnPoint sp)
            {
                sp.Spawn();
            }
        }
    }

    public ClonedObjectBase GetLocalObject(long coid)
    {
        if (Objects.TryGetValue(new TFID(coid, false), out var value))
            return value;

        return null;
    }

    public ClonedObjectBase GetObject(long coid)
    {
        // Try local first, then global
        if (Objects.TryGetValue(new TFID(coid, false), out var localValue))
            return localValue;

        if (Objects.TryGetValue(new TFID(coid, true), out var globalValue))
            return globalValue;

        return null;
    }

    public ClonedObjectBase GetObjectByCoid(long coid)
    {
        // Search by COID only, ignoring the Global flag
        foreach (var kvp in Objects)
        {
            if (kvp.Key.Coid == coid)
                return kvp.Value;
        }

        return null;
    }

    /// <summary>
    /// EnterPoint COID the client expects on the player vehicle (CoidSpawnOwner).
    /// Picks the enter point closest to the map entry position.
    /// </summary>
    public int GetPlayerSpawnOwnerCoid()
    {
        EnterPointTemplate best = null;
        var bestDist = float.MaxValue;
        var entry = MapData.EntryPoint.ToVector3();

        foreach (var template in MapData.Templates.Values)
        {
            if (template is not EnterPointTemplate enterPoint)
                continue;

            var dist = entry.DistSq(enterPoint.Location.ToVector3());
            if (dist < bestDist)
            {
                bestDist = dist;
                best = enterPoint;
            }
        }

        return best?.COID ?? 1;
    }

    public void Fill(MapInfoPacket packet)
    {
        packet.RegionId = -1;
        packet.RegionType = TilesetType.Universal;
        packet.RegionLevel = 1;
        packet.LayerId = 0; // TODO: CVOGCharacter::ChooseLayer
        packet.ObjectiveIndex = ContinentObject.Objective;
        packet.MapName = $"{ContinentObject.MapFileName}.fam";
        packet.IsTown = ContinentObject.IsTown;
        packet.IsArena = ContinentObject.IsArena;
        packet.OwningFaction = ContinentObject.OwningFaction;
        packet.ContinentObjectId = ContinentId;
        packet.IsPersistent = ContinentObject.IsPersistent;
        packet.MapIterationVersion = MapData.IterationVersion;
        packet.ContestedMissionId = ContinentObject.ContestedMission;
        packet.Coid = ContinentId;
        packet.TemporalRandomSeed = 123456789;
        packet.CoidMap = ContinentId;
        packet.NumModulePlacements = 0;
        packet.PositionX = 0.0f;
        packet.PositionY = 0.0f;
        packet.PositionZ = 0.0f;
        packet.WeatherUpdateSize = 0;
    }

    public void EnterMap(ClonedObjectBase clonedObject)
    {
        if (clonedObject is Trigger trigger)
            Triggers.Add(trigger.ObjectId, trigger);

        if (clonedObject is Reaction reaction)
            Reactions.Add(reaction.ObjectId, reaction);

        if (Objects.ContainsKey(clonedObject.ObjectId))
            throw new InvalidOperationException("This object is already on the map!");

        Objects.Add(clonedObject.ObjectId, clonedObject);
    }

    public void LeaveMap(ClonedObjectBase clonedObject)
    {
        if (clonedObject is Trigger trigger)
            Triggers.Remove(trigger.ObjectId);

        if (clonedObject is Reaction reaction)
            Reactions.Remove(reaction.ObjectId);

        if (!Objects.ContainsKey(clonedObject.ObjectId))
            throw new InvalidOperationException("This object is not on the map!");

        Objects.Remove(clonedObject.ObjectId);

        // Clear any trigger states for this object when it leaves the map
        TriggerManager.Instance.ClearTriggersFor(clonedObject.ObjectId.Coid);
    }

    public IEnumerable<GhostObject> ObjectsInRange(GhostObject scopeObject)
    {
        // TODO: proper space partitioning, select entities based on distance!

        return Objects.Select(p => p.Value.Ghost).Where(g =>
        {
            if (g == null)
                return false;

            if (g == scopeObject) // Let itself (GhostCharacter) be in scope
                return true;

            if (g is GhostVehicle && MapData.ContinentObject.IsTown)
                return false;

            if (g is GhostCharacter && !MapData.ContinentObject.IsTown)
                return false;

            return true;
        });
    }

    public void TriggerReactions(ClonedObjectBase activator, List<long> reactions)
    {
        TriggerReactionsInternal(activator, reactions, 0);
    }

    /// <summary>
    /// Sends a single flat 0x206B LogicStateChange reaction (0x28-byte layout).
    /// Alternate client path to 0x206C bitstream GroupReactionCall.
    /// </summary>
    public void SendLogicStateChange(
        TNL.TNLConnection conn,
        long reactionCoid,
        TFID activator,
        bool singleClientOnly = false)
    {
        if (conn is null || activator is null || reactionCoid <= 0)
            return;

        if (!conn.IsSectorStage3Complete)
            return;

        var packet = new LogicStateChangePacket(reactionCoid, activator, singleClientOnly);
        LogLogicStateChangeHex(packet);
        conn.SetOutgoingPacketTag("logic-state");
        try
        {
            conn.SendGamePacket(packet);
        }
        finally
        {
            conn.ClearOutgoingPacketTag();
        }
    }

    /// <summary>
    /// Sends a single 0x206C packet without running server reaction handlers.
    /// </summary>
    public void SendGroupReactionCall(
        TNL.TNLConnection conn,
        TFID activator,
        IReadOnlyList<long> reactionCoids,
        bool singleClientOnly = false)
    {
        if (conn is null || activator is null || reactionCoids.Count == 0)
            return;

        if (!conn.IsSectorStage3Complete)
            return;

        var packet = new GroupReactionCallPacket();
        foreach (var reactionCoid in reactionCoids)
            packet.AddPacket(new LogicStateChangePacket(reactionCoid, activator, singleClientOnly));

        if (packet.PacketCount == 0)
            return;

        LogGroupReactionCallHex(packet);
        conn.SetOutgoingPacketTag("group-reaction");
        try
        {
            // Bitstream parser @ client 0x6374F0 reads RPC buffer from byte 0 (no opcode skip).
            // Opcode is carried separately via TNL RPC type — same as MapInfoPacket.
            conn.SendGamePacket(packet, skipOpcode: true);
        }
        finally
        {
            conn.ClearOutgoingPacketTag();
        }
    }

    /// <summary>
    /// Tutorial-only reaction COIDs safe to register via 0x20B7 after map load.
    /// Excludes triggers (activating them fires Create/Delete chains) and the bulk
    /// reaction/trigger set (582 objects) that caused post-load AV @ 0x00610E2D.
    /// </summary>
    public IReadOnlyList<long> GetTutorialSectorHashPrimeCoids()
    {
        const long giveMission = 14137L;
        const long setActiveObjective = 17935L;
        long[] gateReactions = [17914L, 17915L, 17913L];

        var coids = new HashSet<long>();
        foreach (var coid in GetPerPlayerLoadReactionCoids())
            coids.Add(coid);

        coids.Add(giveMission);
        coids.Add(setActiveObjective);
        foreach (var gate in gateReactions)
            coids.Add(gate);

        var filtered = new List<long>();
        foreach (var coid in coids)
        {
            if (MapData.Templates.TryGetValue(coid, out var template) && template is ReactionTemplate)
                filtered.Add(coid);
        }

        filtered.Sort();
        return filtered;
    }

    /// <summary>
    /// Replay retail InitCreateObject (0x20B7) for curated tutorial reactions only.
    /// Must run after client .fam load (ActivatePendingMap); pre-load bulk x582 AV-crashes.
    /// Two-phase 0x20B7 per COID (activate e5c0 then register e8f4) — see SendInitCreateObjectForCoid.
    /// </summary>
    public int PrimeSectorObjectHash(TNL.TNLConnection conn, string reason)
    {
        if (conn is null)
            return 0;

        var coids = GetTutorialSectorHashPrimeCoids();
        if (coids.Count == 0)
            return 0;

        conn.SetOutgoingPacketTag($"sector-hash-{reason}");
        try
        {
            var sent = 0;
            foreach (var coid in coids)
            {
                SendSectorReactionPrimeForCoid(conn, coid);
                sent++;
            }

            Logger.WriteLog(LogType.Debug,
                "PrimeSectorObjectHash: map={0} count={1} reason={2} spawnFallback=v43 sample=[{3}]",
                ContinentId,
                sent,
                reason,
                string.Join(",", coids.Take(8)));

            return sent;
        }
        finally
        {
            conn.ClearOutgoingPacketTag();
        }
    }

    /// <summary>
    /// v43+: 0x20B7 two-phase then 0x2012/0x2013 spawn fallback when stream hash (e5c0) is empty on client.
    /// MCP: FUN_0080af70 / FUN_004dbef0 register into *(sector+0xE8F4); 0x206C looks up via *(sector+0xE4E8).
    /// </summary>
    public void SendSectorReactionPrimeForCoid(TNL.TNLConnection conn, long coid, int globalPart = 0)
    {
        SendInitCreateObjectForCoid(conn, coid, globalPart);
        SendSpawnReactionObjectForCoid(conn, coid, globalPart);
    }

    /// <summary>
    /// Two-phase 0x20B7 per COID: RegisterExisting=0 → FUN_004db8b0 (stream hash *(sector+0xE5C0));
    /// RegisterExisting=1 → FUN_004de550 → FUN_004dbef0 into *(sector+0xE8F4) for 0x206C lookup via *(sector+0xE4E8).
    /// Retail builder FUN_00606790 only emits flag=1; de550 no-ops unless e5c0 bucket HIT.
    /// </summary>
    public void SendInitCreateObjectForCoid(TNL.TNLConnection conn, long coid, int globalPart = 0)
    {
        if (conn is null)
            return;

        conn.SendGamePacket(new InitCreateObjectPacket
        {
            RegisterExisting = 0,
            ActivateMode = 0,
            Coid = (int)coid,
            GlobalPart = globalPart
        });

        conn.SendGamePacket(new InitCreateObjectPacket
        {
            RegisterExisting = 1,
            ActivateMode = 0,
            Coid = (int)coid,
            GlobalPart = globalPart
        });
    }

    /// <summary>
    /// 0x2013 CreateCreature — Net_HandleSpawnObject @ 0x0080af70 (MCP: FUN_004dbef0 → sector+0xE8F4).
    /// Use when 0x20B7 cannot promote from empty e5c0 stream hash. 0x2012 does not call dbef0 on create.
    /// </summary>
    public void SendSpawnReactionObjectForCoid(TNL.TNLConnection conn, long coid, int globalPart = 0)
    {
        if (conn is null || coid <= 0 || coid > int.MaxValue)
            return;

        if (!MapData.Templates.TryGetValue(coid, out var template) || template is not ReactionTemplate)
            return;

        var cloneBase = AssetManager.Instance.GetCloneBase(template.CBID);
        if (cloneBase is not CloneBaseObject cloneObj)
        {
            Logger.WriteLog(LogType.Error,
                "SendSpawnReactionObject: map={0} coid={1} CBID={2} not CloneBaseObject",
                ContinentId,
                coid,
                template.CBID);
            return;
        }

        var spawnPos = MapData.EntryPoint.ToVector3();
        var packet = new CreateCreaturePacket
        {
            CBID = template.CBID,
            ObjectId = new TFID((int)coid, globalPart != 0),
            CoidStore = -1,
            CurrentHealth = cloneObj.SimpleObjectSpecific.MaxHitPoint,
            MaximumHealth = cloneObj.SimpleObjectSpecific.MaxHitPoint,
            Value = cloneObj.CloneBaseSpecific.BaseValue,
            Faction = template.Faction,
            TeamFaction = 0,
            CustomValue = 0,
            Position = spawnPos,
            Rotation = Quaternion.Default,
            Scale = template.Scale > 0 ? template.Scale : 1f,
            Quantity = 1,
            IsCorpse = false,
            IsIdentified = true,
            PossibleMissionItem = false,
            TempItem = false,
            WillEquip = false,
            IsInInventory = false,
            IsItemLink = false,
            IsBound = false,
            UsesLeft = cloneObj.SimpleObjectSpecific.MaxUses,
            CustomizedName = string.Empty,
            MadeFromMemory = false,
            IsMail = false,
            IsKit = false,
            IsInfinite = false,
            MaxGadgets = 0,
            ItemTemplateId = -1,
            RequiredLevel = cloneObj.SimpleObjectSpecific.RequiredLevel,
            RequiredCombat = cloneObj.SimpleObjectSpecific.RequiredCombat,
            RequiredPerception = cloneObj.SimpleObjectSpecific.RequiredPerception,
            RequiredTech = cloneObj.SimpleObjectSpecific.RequiredTech,
            RequiredTheory = cloneObj.SimpleObjectSpecific.RequiredTheory,
            SkillLevel1 = 1,
            SkillLevel2 = 1,
            SkillLevel3 = 1,
        };

        conn.SendGamePacket(packet);

        MissionSyncLogger.Log(
            "SectorSpawn: 0x2013 map={0} coid={1} cbid={2} tfid=({3},{4}) pos=({5:F1},{6:F1},{7:F1}) build={8}",
            ContinentId,
            coid,
            template.CBID,
            packet.ObjectId.Coid,
            packet.ObjectId.Global ? 1 : 0,
            spawnPos.X,
            spawnPos.Y,
            spawnPos.Z,
            BuildInfo.MissionSyncBuildTag);
    }

    /// <summary>
    /// Ordered reaction COIDs from the map PerPlayerLoadTrigger (e.g. 16217 on tutorial 707).
    /// </summary>
    public IReadOnlyList<long> GetPerPlayerLoadReactionCoids()
    {
        var triggerCoid = MapData.PerPlayerLoadTrigger;
        if (triggerCoid <= 0)
            return Array.Empty<long>();

        if (!Triggers.TryGetValue(new TFID(triggerCoid, false), out var trigger))
            return Array.Empty<long>();

        return trigger.Template.Reactions;
    }

    /// <summary>
    /// Fires the map's PerPlayerLoadTrigger (e.g. 16217 on tutorial 707).
    /// Retail client runs this locally on zone load; server must replay via 0x206C for GiveMission 14137.
    /// </summary>
    public bool FirePerPlayerLoadTrigger(Character character)
    {
        var triggerCoid = MapData.PerPlayerLoadTrigger;
        if (triggerCoid <= 0 || character == null)
            return false;

        if (!Triggers.TryGetValue(new TFID(triggerCoid, false), out var trigger))
        {
            Logger.WriteLog(LogType.Error,
                "Map {0}: PerPlayerLoadTrigger {1} not found",
                ContinentId,
                triggerCoid);
            return false;
        }

        Logger.WriteLog(LogType.Debug,
            "FirePerPlayerLoadTrigger: map={0} trigger={1} reactions={2} char={3}",
            ContinentId,
            triggerCoid,
            trigger.Template.Reactions.Count,
            character.Name);

        foreach (var reactionCoid in trigger.Template.Reactions)
            TriggerReactions(character, [reactionCoid]);

        return true;
    }

    private void TriggerReactionsInternal(ClonedObjectBase activator, List<long> reactions, int depth)
    {
        const int MaxReactionDepth = 10;
        if (depth >= MaxReactionDepth)
        {
            Logger.WriteLog(LogType.Error, $"Reaction chain exceeded max depth of {MaxReactionDepth}, stopping to prevent infinite loop");
            return;
        }

        var clientPacket = new GroupReactionCallPacket();
        GroupReactionCallPacket broadcastPacket = null;
        GroupReactionCallPacket convoyPacket = null;
        var childReactionsToTrigger = new List<List<long>>();

        foreach (var reactionCoid in reactions)
        {
            var foundObj = Objects.FirstOrDefault(o => o.Key.Coid == reactionCoid && !o.Key.Global);
            if (foundObj.Value is not Reaction reaction)
            {
                Logger.WriteLog(LogType.Error, $"Map {MapData.ContinentObject.Id} tried to trigger reaction {reactionCoid}, but the Reaction object isn't found!");
                continue;
            }

            //Logger.WriteLog(LogType.Debug, $"Processing reaction {reactionCoid} ({reaction.Template.ReactionType}), depth={depth}");

            if (reaction.TriggerIfPossible(activator))
            {
                var packet = new LogicStateChangePacket(reaction.ObjectId.Coid, activator.ObjectId, false);

                clientPacket.AddPacket(packet);

                if (reaction.Template.DoForAllPlayers)
                {
                    broadcastPacket ??= new GroupReactionCallPacket();
                    broadcastPacket.AddPacket(packet);
                }

                if (reaction.Template.DoForConvoy)
                {
                    convoyPacket ??= new GroupReactionCallPacket();
                    convoyPacket.AddPacket(packet);
                }

                // Queue child reactions for processing after this batch
                if (reaction.Template.Reactions.Count > 0)
                {
                    Logger.WriteLog(LogType.Debug, $"Reaction {reactionCoid} has {reaction.Template.Reactions.Count} child reactions to trigger");
                    childReactionsToTrigger.Add(reaction.Template.Reactions);
                }
            }
        }

        if (clientPacket.PacketCount > 0)
        {
            var character = activator.GetAsCharacter() ?? activator.GetSuperCharacter(false);
            var conn = character?.OwningConnection;
            if (conn is not null && conn.IsSectorStage3Complete)
            {
                LogGroupReactionCallHex(clientPacket);
                conn.SendGamePacket(clientPacket, skipOpcode: true);
            }
        }

        // Process child reactions after sending the parent reaction packets
        foreach (var childReactions in childReactionsToTrigger)
        {
            TriggerReactionsInternal(activator, childReactions, depth + 1);
        }

        if (broadcastPacket is not null)
        {
            // TODO: broadcast packet to map
        }

        if (convoyPacket is not null)
        {
            // TODO: broadcast packet to convoy
        }
    }

    private static void LogLogicStateChangeHex(LogicStateChangePacket packet)
    {
        using var stream = new MemoryStream(64);
        using var writer = new BinaryWriter(stream);
        writer.Write((int)GameOpcode.LogicStateChange);
        packet.Write(writer);
        stream.SetLength(stream.Position);

        var hex = new StringBuilder((int)stream.Length * 3);
        foreach (var b in stream.ToArray())
            hex.Append(b.ToString("X2")).Append(' ');

        MissionSyncLogger.Log(
            "LogicStateChange(0x206B) coid={0} hex={1}",
            packet.ReactionCoid,
            hex.ToString().TrimEnd());
    }

    private static void LogGroupReactionCallHex(GroupReactionCallPacket packet)
    {
        using var stream = new MemoryStream(64);
        using var writer = new BinaryWriter(stream);
        packet.Write(writer);
        stream.SetLength(stream.Position);

        var hex = new StringBuilder((int)stream.Length * 3);
        foreach (var b in stream.ToArray())
            hex.Append(b.ToString("X2")).Append(' ');

        MissionSyncLogger.Log(
            "GroupReactionCall(0x206C) count={0} rpcPayload={1}",
            packet.PacketCount,
            hex.ToString().TrimEnd());
    }
}
