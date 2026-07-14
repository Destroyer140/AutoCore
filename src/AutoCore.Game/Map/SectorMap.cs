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
    // ===== SCAR interest/scope levers + infra (#14/#15) — grafted onto OUR SectorMap. =====
    /// <summary>Isolation lever: foreign global vehicles CreateVehicle + ObjectInScope. Local vehicle unaffected.</summary>
    public static bool ScopeGlobalVehicles { get; set; } = true;
    /// <summary>Isolation lever: CreateVehicle for foreign global vehicles (may still ghost).</summary>
    public static bool ScopeGlobalVehicleCreate { get; set; } = true;
    /// <summary>Foreign global ObjectInScope (ghost) only. ON by default (comb-r4 production; SCAR TRUE).</summary>
    public static bool ScopeGlobalVehicleGhost { get; set; } = true;
    /// <summary>
    /// Renamed from SCAR's <c>SendGroupReactionCall</c> bool to dodge our <see cref="SendGroupReactionCall"/>
    /// METHOD name. When false the method early-returns without emitting 0x206C.
    /// </summary>
    public static bool EmitGroupReactionCall { get; set; } = true;
    /// <summary>Route scope via PerformScopeQuery/InterestSelector (true, comb-r4 default) vs legacy ObjectsInRange (false).</summary>
    public static bool EnableInterestScopeQuery { get; set; } = true;

    /// <summary>NPC creatures/vehicles currently on this map with an active <see cref="Npc.NpcAiState"/>.</summary>
    public List<ClonedObjectBase> NpcAiEntities { get; } = new();
    /// <summary>Live <see cref="Character"/> count on this map, maintained by EnterMap/LeaveMap.</summary>
    public int PlayerCount { get; private set; }
    /// <summary>Live players on this map, maintained by EnterMap/LeaveMap. Tier-1 scope: always ghosted.</summary>
    public List<Character> Players { get; } = new();
    /// <summary>XZ spatial index of the map's entities, maintained by EnterMap/LeaveMap.</summary>
    public SpatialHashGrid Grid { get; private set; } = new();
    // ===== end SCAR interest infra =====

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

    /// <summary>
    /// Builds a minimal in-memory map for unit tests (no GLM/WAD I/O).
    /// </summary>
    internal static SectorMap CreateForTests(ContinentObject continentObject, Vector4 entryPoint)
    {
        ArgumentNullException.ThrowIfNull(continentObject);

        var map = (SectorMap)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SectorMap));
        var mapData = new MapData(continentObject);
        typeof(MapData).GetProperty(nameof(MapData.EntryPoint))!
            .SetValue(mapData, entryPoint);

        typeof(SectorMap).GetField($"<{nameof(ContinentId)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, continentObject.Id);
        typeof(SectorMap).GetField($"<{nameof(MapData)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, mapData);
        typeof(SectorMap).GetField($"<{nameof(Objects)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new Dictionary<TFID, ClonedObjectBase>());
        typeof(SectorMap).GetField($"<{nameof(Triggers)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new Dictionary<TFID, Trigger>());
        typeof(SectorMap).GetField($"<{nameof(Reactions)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new Dictionary<TFID, Reaction>());
        // SCAR seam (#14/#15): GetUninitializedObject skips field initializers — set the interest infra too.
        typeof(SectorMap).GetField($"<{nameof(NpcAiEntities)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new List<ClonedObjectBase>());
        typeof(SectorMap).GetField($"<{nameof(Players)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new List<Character>());
        typeof(SectorMap).GetField($"<{nameof(Grid)}>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(map, new SpatialHashGrid());

        map.LocalCoidCounter = mapData.HighestCoid + 1;
        return map;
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

        ApplyOnLoadInvincibility();
    }

    /// <summary>
    /// Apply the map's "onstart" invincibility SERVER-SIDE at load. RE 2026-07-07 (see
    /// memory condenser-and-onload-triggers): the client fires map-load "onstart" triggers
    /// (doOnActivate + no-collision, self-firing) whose MakeInvincible reactions protect the map's
    /// initial-state objects — on map 707 that's trigger 16217 -> 7 MakeInvincible reactions covering
    /// ~2,400 objects (walls, the Malfunctioning Condenser 9301, etc.). AutoCore's TriggerManager only
    /// fires on collision / on-death / variable-change, so this initial invincibility was NEVER applied,
    /// leaving those objects wrongly destroyable by cone fire (the boost-pad walls) and the condenser
    /// exposed. We apply it authoritatively here: for each self-firing onstart trigger, set IsInvincible
    /// on the Objects[] of its MakeInvincible/MakeNotInvincible reactions. Only these two reaction types
    /// are applied server-side; the per-player onstart reactions (GiveMission 554, GiveItem, (Re)Lock)
    /// are already handled by the tutorial replay path (TNLConnection.Missions / PrimeSectorObjectHash).
    /// Runtime toggles still work: the Quick-Thinking collision trigger 16349 fires MakeNotInvincible on
    /// the condenser to make it killable at the right step.
    /// </summary>
    private void ApplyOnLoadInvincibility()
    {
        var referenced = BuildReferencedTriggerSet();

        var applied = 0;
        foreach (var tmpl in MapData.Templates.Values)
        {
            if (tmpl is not TriggerTemplate trg) continue;
            if (!IsSelfFiringOnLoadTrigger(trg, referenced)) continue;

            foreach (var rc in trg.Reactions)
            {
                if (!MapData.Templates.TryGetValue(rc, out var rt) || rt is not ReactionTemplate reaction)
                    continue;

                bool invincible;
                if (reaction.ReactionType == ReactionType.MakeInvincible) invincible = true;
                else if (reaction.ReactionType == ReactionType.MakeNotInvincbile) invincible = false;
                else continue; // only invincibility toggles are applied server-side here

                foreach (var objCoid in reaction.Objects)
                {
                    var obj = GetObjectByCoid(objCoid);
                    if (obj != null)
                    {
                        obj.SetInvincible(invincible);
                        applied++;
                    }
                }
            }
        }

        if (applied > 0)
            Logger.WriteLog(LogType.Initialize,
                "SectorMap {0}: applied on-load invincibility to {1} object(s) from onstart triggers", ContinentId, applied);
    }

    /// <summary>
    /// Trigger COIDs that are REFERENCED — fired on-death via an object's TriggerEvents slot, or fired by an
    /// Activate reaction — and therefore must NOT be treated as self-firing "onstart" (map-load) triggers.
    /// This is what separates the real onstart setup trigger (map 707's 16217) from identically-shaped
    /// triggers that fire later on a reference (e.g. the condenser FX-cleanup trigger 14128 via TriggerEvents[0]).
    /// </summary>
    private HashSet<long> BuildReferencedTriggerSet()
    {
        var referenced = new HashSet<long>();
        foreach (var tmpl in MapData.Templates.Values)
        {
            if (tmpl.TriggerEvents != null)
                foreach (var te in tmpl.TriggerEvents)
                    if (te >= 0) referenced.Add(te);
            if (tmpl is ReactionTemplate ar && ar.ReactionType == ReactionType.Activate)
                foreach (var o in ar.Objects) referenced.Add(o);
        }

        return referenced;
    }

    /// <summary>
    /// A self-firing "onstart" trigger: activate-fired (not collision), unconditional, and not referenced by
    /// any on-death/Activate path. These are the map-load setup triggers that run once when the sector loads.
    /// </summary>
    private static bool IsSelfFiringOnLoadTrigger(TriggerTemplate trg, HashSet<long> referenced)
        => trg.DoOnActivate && !trg.DoCollision && trg.Conditions.Count == 0 && !referenced.Contains(trg.COID);

    /// <summary>
    /// Fire the map's designated PlayerOnLoad trigger for one entering player — the AUTHENTIC map-load grant
    /// mechanism (RE 2026-07-07, memory condenser-and-onload-triggers). The client's CVOGSectorMap::AddCharacter
    /// calls DoPlayerOnLoadTrigger @0x4cdcc0, which fetches the SINGLE trigger whose COID the .fam header stores
    /// in the sector-map PlayerOnLoad slot (+0xe7e4) — AutoCore parses this as MapData.PerPlayerLoadTrigger — and
    /// fires it. It is NOT a flag rule: the map explicitly NAMES its on-load trigger, so a bypass trigger that
    /// merely shares the onstart flag profile (biomek 18655, a maptransfer that would teleport the player out of
    /// the tutorial) can never fire at load. Verified against the three tutorial maps:
    ///   707 (Human)  -> 16217 -> GiveMission 554  "New Day Dawning"
    ///   698 (Mutant) -> 4689  -> Activate 4690 -> GiveMission 2967 "The Warrior's Path"  (Activate cascade)
    ///   708 (Biomek) -> -1 (none; the biomek intro 2966 is a drive-to-Dunlap COLLISION trigger, by design)
    /// The whole trigger is fired (not just its GiveMission) because the mutant grant sits behind the Activate
    /// cascade. Routed through the normal reaction path: HandleGiveMission grants+tracks from gv1,
    /// HandleActivateCascade walks the mutant chain, and TriggerReactionsInternal forwards the 0x206C to the
    /// client (correct activator TFID now that the boost-pad serialization fix landed). Conditions are honored.
    /// </summary>
    public void FireOnLoadPlayerMissions(ClonedObjectBase activator)
    {
        if (activator == null)
            return;

        var trigCoid = MapData.PerPlayerLoadTrigger;
        if (trigCoid < 0)   // no designated PlayerOnLoad trigger (e.g. biomek 708 — intro is collision-driven)
            return;

        if (!MapData.Templates.TryGetValue(trigCoid, out var tmpl) || tmpl is not TriggerTemplate trg
            || trg.Reactions.Count == 0)
            return;

        Logger.WriteLog(LogType.Debug,
            "SectorMap {0}: firing PlayerOnLoad trigger {1} ({2} reaction(s)) for activator {3}",
            ContinentId, trigCoid, trg.Reactions.Count, activator.ObjectId.Coid);

        TriggerReactions(activator, trg.Reactions);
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
        // Idempotent entry: a re-enter/reconnect desync must not crash the tick. No-op if already
        // present (SCAR 4d9dcd6) — guarding first also avoids double-adding to Triggers/Reactions.
        if (Objects.ContainsKey(clonedObject.ObjectId))
        {
            Logger.WriteLog(LogType.Error,
                "SectorMap {0}: EnterMap ignoring object coid={1}; already on the map",
                ContinentId, clonedObject.ObjectId?.Coid ?? -1);
            return;
        }

        if (clonedObject is Trigger trigger)
            Triggers.Add(trigger.ObjectId, trigger);

        if (clonedObject is Reaction reaction)
            Reactions.Add(reaction.ObjectId, reaction);

        // SCAR seam (#14/#15): interest bookkeeping (pure data, no wire). Maintained unconditionally so a
        // live engine flip needs no re-population; scope routing is separately gated by EnableInterestScopeQuery.
        if (clonedObject is Character character)
        {
            PlayerCount++;
            Players.Add(character);
            character.MapPresence.EnsureContinent(ContinentId);
        }

        if (HasNpcAi(clonedObject))
            NpcAiEntities.Add(clonedObject);

        Grid.Add(clonedObject);

        Objects.Add(clonedObject.ObjectId, clonedObject);
    }

    /// <summary>True when a Creature/Vehicle carries a live server-side AI state (NPC.md).</summary>
    private static bool HasNpcAi(ClonedObjectBase clonedObject)
    {
        return clonedObject switch
        {
            Creature creature => creature.NpcAi != null,
            Vehicle vehicle => vehicle.NpcAi != null,
            _ => false
        };
    }

    /// <summary>
    /// Resolves a map path (ObjectTemplate type 70 MapPathTemplate) from the header Templates table by COID.
    /// </summary>
    public bool TryGetMapPath(long coid, out MapPathTemplate mapPath)
    {
        mapPath = null;
        if (coid <= 0)
            return false;

        if (MapData.Templates.TryGetValue(coid, out var template) && template is MapPathTemplate found)
        {
            mapPath = found;
            return true;
        }

        return false;
    }

    public void LeaveMap(ClonedObjectBase clonedObject)
    {
        // Idempotent teardown: an object whose Map still points here but which is no longer in Objects
        // (e.g. dropped by a world reset under PlayerCount drift) is already in the desired state. Never
        // throw — a throw here propagates through SetMap -> EndCharacterSession -> OnConnectionTerminated
        // into the MainLoop tick and aborts the rest of the disconnect teardown (SCAR 4d9dcd6).
        if (!Objects.ContainsKey(clonedObject.ObjectId))
        {
            Logger.WriteLog(LogType.Error,
                "SectorMap {0}: LeaveMap ignoring object coid={1}; not on the map (already removed)",
                ContinentId, clonedObject.ObjectId?.Coid ?? -1);
            return;
        }

        if (clonedObject is Trigger trigger)
            Triggers.Remove(trigger.ObjectId);

        if (clonedObject is Reaction reaction)
            Reactions.Remove(reaction.ObjectId);

        // SCAR seam (#14/#15): mirror the EnterMap interest bookkeeping.
        if (clonedObject is Character character)
        {
            if (PlayerCount > 0)
                PlayerCount--;
            Players.Remove(character);
        }

        NpcAiEntities.Remove(clonedObject);
        Grid.Remove(clonedObject);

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

    // ===== SCAR interest scope query (#14/#15) — grafted onto OUR SectorMap. =====
    // Reusable per-map scratch buffers (single-threaded on the sector loop; not thread-safe by design).
    private readonly List<ClonedObjectBase> _scopeNearby = new();
    private readonly List<ClonedObjectBase> _scopeMissionGivers = new();
    private readonly List<ClonedObjectBase> _scopeSelected = new();

    /// <summary>
    /// Scope selection for one connection. Delegated to by <see cref="GhostCharacter.PerformScopeQuery"/>.
    /// When <see cref="EnableInterestScopeQuery"/> is false (default), reproduces the comb-r2 legacy
    /// scope-everything path EXACTLY (byte-identical wire). When true, runs distance/tier interest
    /// management via the spatial grid + <see cref="InterestSelector"/>.
    ///
    /// NOTE: SCAR's full foreign-NPC-vehicle create/reghost/owner-attach machinery (which needs a large
    /// TNLConnection foreign-vehicle tracking surface + ForeignNpcDriverWire owner-attach) is intentionally
    /// NOT ported here — it is the Phase-4 experiment. Foreign global vehicles are gated on
    /// <see cref="ScopeGlobalVehicles"/>/<see cref="ScopeGlobalVehicleGhost"/> as in the legacy path.
    /// </summary>
    public void PerformScopeQuery(GhostObject scopeObject, Character self, global::TNL.Entities.GhostConnection connection)
    {
        if (!EnableInterestScopeQuery)
        {
            // Legacy comb-r2 scope: everything ObjectsInRange except own char + own vehicle ghost.
            var ownCharGhost = self?.Ghost;
            var ownVehGhost = self?.CurrentVehicle?.Ghost;
            foreach (var ghost in ObjectsInRange(scopeObject))
            {
                if (ghost == ownCharGhost || ghost == ownVehGhost)
                    continue;
                connection.ObjectInScope(ghost);
            }

            return;
        }

        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(connection);

        var center = self.CurrentVehicle?.Position ?? self.Position;
        var queryRadius = Math.Max(InterestSelector.BaseScopeDropRadius, InterestSelector.MissionGiverDropRadius);
        Grid.QueryRadius(center, queryRadius, _scopeNearby);

        _scopeMissionGivers.Clear();
        foreach (var entity in _scopeNearby)
        {
            if (entity is Creature { IsMissionGiver: true } and not Character)
                _scopeMissionGivers.Add(entity);
        }

        // List<Character> flows in as IReadOnlyList<ClonedObjectBase> via covariance — no copy.
        InterestSelector.Select(
            self,
            center,
            ContinentObject.IsTown,
            Players,
            _scopeMissionGivers,
            _scopeNearby,
            entity => entity.Ghost != null && entity.Ghost.IsGhostedTo(connection),
            _scopeSelected);

        foreach (var entity in _scopeSelected)
        {
            var ghost = entity.Ghost;
            if (ghost == null)
                continue;

            // The local vehicle has already been constructed by CreateVehicleExtended. Re-sending
            // GhostVehicle's initial clears the client's wheelset and crashes the renderer.
            if (entity is Vehicle localVehicle && IsLocalPlayerVehicle(localVehicle, self))
                continue;

            var foreignGlobalVehicle = entity is Vehicle veh
                && entity.ObjectId.Global
                && !IsLocalPlayerVehicle(veh, self);

            if (foreignGlobalVehicle && (!ScopeGlobalVehicles || !ScopeGlobalVehicleGhost))
                continue;

            connection.ObjectInScope(ghost);
        }
    }

    /// <summary>True when <paramref name="vehicle"/> is the scoping character's current vehicle.</summary>
    internal static bool IsLocalPlayerVehicle(Vehicle vehicle, Character self)
    {
        if (vehicle == null || self == null)
            return false;
        return ReferenceEquals(vehicle, self.CurrentVehicle);
    }
    // ===== end SCAR interest scope query =====

    // Cascade cycle guard: some map reaction networks are cyclic (e.g. map 694 8278->8279->8280->8278
    // via Activate->trigger->Activate). Each HandleActivateCascade -> TriggerReactions re-entry restarts
    // TriggerReactionsInternal at depth 0, so the depth cap never trips -> infinite recursion -> server
    // stack-overflow crash. Track reactions already fired in the CURRENT cascade and skip re-firing them;
    // the visited set is cleared only when the outermost cascade unwinds (re-entry counter hits 0).
    private readonly HashSet<long> _cascadeVisited = new();
    private int _cascadeReentry;

    public void TriggerReactions(ClonedObjectBase activator, List<long> reactions)
    {
        _cascadeReentry++;
        try
        {
            TriggerReactionsInternal(activator, reactions, 0);
        }
        finally
        {
            if (--_cascadeReentry == 0)
                _cascadeVisited.Clear();
        }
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
        // SCAR seam (#14/#15): renamed lever shim. Delete if the lever proves unnecessary.
        if (!EmitGroupReactionCall)
            return;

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
    /// Mission-relevant reaction COIDs to register via 0x20B7 after map load so the client's 0x206C
    /// CVOGReaction_Lookup HITs and forwarded mission reactions (GiveMission/CompleteObjective/…) actually
    /// apply. GENERALIZED (R2): was tutorial-707-only; now works on ANY map. Bounded to the per-player-load
    /// chain + mission-type reactions referenced by triggers (NOT the bulk 582-object set that caused the
    /// post-load AV @ 0x00610E2D), and self-filters off-707 (the hardcoded tutorial coids only resolve on 707).
    /// Superset of the old tutorial set on 707, so 707 priming cannot regress. Empty on maps with no mission
    /// reactions → the prime machinery no-ops there (same as before this change).
    /// </summary>
    public IReadOnlyList<long> GetMissionReactionPrimeCoids()
    {
        var coids = new HashSet<long>();

        // 1) The map's per-player on-load reaction chain (the grant path) — generic, any map.
        foreach (var coid in GetPerPlayerLoadReactionCoids())
            coids.Add(coid);

        // 2) Tutorial-707 hardcoded coids (kept for guaranteed no-regression; self-filter off-707 below).
        coids.Add(14137L); // GiveMission
        coids.Add(17935L); // SetActiveObjective
        coids.Add(17914L); coids.Add(17915L); coids.Add(17913L); // gate Delete/UnlockContObj

        // 3) Generic: every mission-type reaction referenced by a trigger on this map.
        foreach (var template in MapData.Templates.Values)
        {
            if (template is not TriggerTemplate trigger)
                continue;
            foreach (var rcoid in trigger.Reactions)
            {
                if (MapData.Templates.TryGetValue(rcoid, out var rt) && rt is ReactionTemplate reaction
                    && IsMissionPrimeReactionType(reaction.ReactionType))
                    coids.Add(rcoid);
            }
        }

        // Keep only real ReactionTemplates on THIS map (drops the hardcoded 707 coids off-707).
        var filtered = new List<long>();
        foreach (var coid in coids)
        {
            if (MapData.Templates.TryGetValue(coid, out var template) && template is ReactionTemplate)
                filtered.Add(coid);
        }

        filtered.Sort();
        return filtered;
    }

    private static bool IsMissionPrimeReactionType(ReactionType t) => t is
        ReactionType.GiveMission or ReactionType.CompleteObjective or ReactionType.FailMission
        or ReactionType.SetActiveObjective or ReactionType.UnlockContObj or ReactionType.RelockContObj
        or ReactionType.GiveMissionDialog or ReactionType.AddMissionString or ReactionType.DelMissionString;

    /// <summary>
    /// Replay retail InitCreateObject (0x20B7) for curated tutorial reactions only.
    /// Must run after client .fam load (ActivatePendingMap); pre-load bulk x582 AV-crashes.
    /// Two-phase 0x20B7 per COID (activate e5c0 then register e8f4) — see SendInitCreateObjectForCoid.
    /// </summary>
    public int PrimeSectorObjectHash(TNL.TNLConnection conn, string reason)
    {
        if (conn is null)
            return 0;

        var coids = GetMissionReactionPrimeCoids();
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

            // Cycle guard: if this reaction already fired in the current cascade, skip it — re-firing
            // means a loop (Activate->trigger->Activate) that would recurse until the server crashes.
            if (!_cascadeVisited.Add(reactionCoid))
            {
                Logger.WriteLog(LogType.Debug, $"Reaction {reactionCoid} already fired this cascade — skipping (cycle guard)");
                continue;
            }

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
