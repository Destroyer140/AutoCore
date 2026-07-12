namespace AutoCore.Game.Entities;

using AutoCore.Game.Constants;
using AutoCore.Game.CloneBases;
using AutoCore.Game.CloneBases.Specifics;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Mission;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Utils;
using System.Collections.Generic;
using System.Linq;

public class SpawnPoint : ClonedObjectBase
{
    // NOTE: Let's not duplicate this data, if we don't need to create new spawnpoints manually!
    public SpawnPointTemplate Template { get; }

    // Creatures this point currently has alive (pruned on death via OnCreatureDied). Drives the authentic
    // per-slot count fill + RespawnTime repopulation, mirroring CVOGSpawnPoint::CreateAIList @0x566490.
    private readonly List<Creature> _live = new();

    public override int GetBareTeamFaction() => Faction;
    public override int GetCurrentHP() => CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;
    public override int GetMaximumHP() => CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;

    public SpawnPoint(SpawnPointTemplate template)
    {
        Template = template;
    }

    public override void CreateGhost()
    {
        // NO GHOST!
    }

    /// <summary>Initial population: vehicle slots spawn once; every creature slot fills to a random count in
    /// [Lower, Upper] (authentic CreateAIList spawns from ALL slots, not one). Respawn is death-driven.</summary>
    public bool Spawn()
    {
        // Vehicle slots (rare) still spawn once — no counts/respawn for them.
        foreach (var sl in Template.Spawns)
        {
            if (sl == null || sl.SpawnType == -1 || sl.IsTemplate)
                continue;

            var cb = AssetManager.Instance.GetCloneBase(sl.SpawnType);
            if (cb == null)
                continue;

            if (cb.Type == CloneBaseObjectType.Vehicle)
                SpawnVehicle(cb.CloneBaseSpecific.CloneBaseId);
            else if (cb.Type != CloneBaseObjectType.Creature)
                Logger.WriteLog(LogType.Error, $"SpawnPoint {Template.COID} wants to spawn object with type {cb.Type}!");
        }

        FillCreatures(initial: true);
        return true;
    }

    // A template vehicle spawned by this point (one-shot; RespawnTime=-1). Tracked to avoid a double-spawn if the
    // Activate reaction fires twice.
    private Vehicle _liveTemplateVehicle;

    /// <summary>
    /// Spawn this point's IsTemplate vehicle slot(s) — the piece the client's CVOGSpawnPoint::CreateTemplateAI
    /// does but AutoCore's Spawn()/FillCreatures skip (IsTemplate slots are deliberately not built at load).
    /// Called when the point is ACTIVATED by a reaction (Reaction.HandleActivateCascade routes Activate-of-a-
    /// SpawnPoint here) — e.g. Final Exam trigger 14142 Activate[14138] spawns Gunny's car #580. Builds a real
    /// Vehicle from the tVehicleTemplate (chassis + wheelset + turret + armor + HP + faction), stamps TemplateId
    /// (kill-credit key), and carries the point's TriggerEvents so the car's death fires the linked trigger
    /// (15818 -> GunnySiouxII + Back Range unlock). Gated behind Map707FinalExam.Enabled (default OFF).
    /// See data/re_reports/template_vehicle_580_car_spawn_design.md.
    /// </summary>
    public void SpawnTemplateSlot()
    {
        if (!Map707FinalExam.Enabled || Map == null)
            return;

        if (_liveTemplateVehicle != null && _liveTemplateVehicle.Map != null)
            return; // already spawned and still alive

        foreach (var sl in Template.Spawns)
        {
            if (sl == null || sl.SpawnType == -1 || !sl.IsTemplate)
                continue;

            var template = AssetManager.Instance.GetVehicleTemplate(sl.SpawnType);
            if (template == null)
            {
                Logger.WriteLog(LogType.Error,
                    "SpawnPoint {0}: no tVehicleTemplate #{1} (IsTemplate slot) — cannot spawn template vehicle",
                    ObjectId.Coid, sl.SpawnType);
                continue;
            }

            var vehicle = new Vehicle();
            var counter = Map.LocalCoidCounter;
            var vehId = MapNpcIdentity.AllocateCoid(ref counter); // high range: avoids client crash 0x005D262A
            vehicle.SetCoid(vehId.Coid, vehId.Global);
            vehicle.InitializeFromTemplate(template, Faction, ref counter);
            Map.LocalCoidCounter = counter;

            vehicle.Layer = Layer;
            vehicle.Position = Position;
            vehicle.Rotation = Rotation;

            // Carry this point's on-death trigger so the car's death fires it (15818 for #580).
            if (Template.TriggerEvents is { Length: > 0 } && Template.TriggerEvents[0] >= 0)
                vehicle.OnDeathTriggerCoid = Template.TriggerEvents[0];

            vehicle.SetMap(Map);
            vehicle.CreateGhost();
            vehicle.Ghost?.SetMaskBits(GhostObject.PositionMask);
            _liveTemplateVehicle = vehicle;

            Logger.WriteLog(LogType.Initialize,
                "SpawnPoint {0}: spawned template vehicle #{1} '{2}' coid={3} chassis={4} turret={5} armor={6} hp={7} faction={8} onDeathTrig={9}",
                ObjectId.Coid, template.Id, template.Name, vehId.Coid, template.ChassisCbid,
                template.TurretWeaponCbid, template.ArmorCbid, template.BaseHp, Faction, vehicle.OnDeathTriggerCoid);
        }
    }

    /// <summary>Fill every creature slot up to a fresh random [Lower, Upper] target minus its living count.
    /// On respawn ticks (initial == false) a per-tick SpawnChance roll can defer the refill.</summary>
    private void FillCreatures(bool initial)
    {
        if (Map == null)
            return; // map unloaded between a scheduled respawn and now — abandon it

        // SpawnChance gates RESPAWNS only (initial spawn is unconditional); 0 or >=100 = always refill.
        if (!initial)
        {
            var chance = Template.SpawnChance;
            if (chance > 0 && chance < 100 && System.Random.Shared.Next(100) >= chance)
                return; // failed the roll this tick; the next death re-arms the timer
        }

        _live.RemoveAll(c => c == null || c.Map == null);

        for (var slot = 0; slot < Template.Spawns.Count; slot++)
        {
            var sl = Template.Spawns[slot];
            if (sl == null || sl.SpawnType == -1 || sl.IsTemplate)
                continue;

            var cb = AssetManager.Instance.GetCloneBase(sl.SpawnType);
            if (cb == null || cb.Type != CloneBaseObjectType.Creature)
                continue;

            int lower = sl.LowerNumberOfSpawns;
            int upper = sl.UpperNumberOfSpawns < lower ? lower : sl.UpperNumberOfSpawns;
            var target = upper > lower ? System.Random.Shared.Next(lower, upper + 1) : lower;

            var alive = _live.Count(c => c.SpawnSlot == slot);
            for (var i = alive; i < target; i++)
            {
                var creature = SpawnCreature(cb.CloneBaseSpecific.CloneBaseId, sl, slot);
                if (creature != null)
                    _live.Add(creature);
            }
        }
    }

    /// <summary>Called from Creature.OnDeath (resolved via SpawnOwner): drop the corpse and, if this point
    /// respawns (RespawnTime > 0), schedule a population refill. Repeated deaths reset the same timer.</summary>
    public void OnCreatureDied(Creature creature)
    {
        _live.Remove(creature);

        // RespawnTime is authored in MILLISECONDS, not seconds (map 707 carries -1 = "no respawn",
        // plus 1 and 120000 = 2 min; the client's StartRespawn uses the same ms unit as its 5000ms
        // partial-refill retry). -1 / any <= 0 disables respawn for this point (tutorial one-time clears).
        var respawnMs = (long)Template.RespawnTime;
        if (respawnMs > 0)
            SpawnManager.Instance.ScheduleRespawn($"respawn_{ObjectId.Coid}", respawnMs, () => FillCreatures(initial: false));
    }

    /// <summary>
    /// Foot-to-origin height for the shared humanoid body (creature.cache / humanoid.cache in physics.glm).
    /// Half-extent ≈ 1.1803. See Documentation/NPC_SPAWN_HEIGHT.md and client CVOGSpawnPoint::CreateCreature.
    /// </summary>
    internal const float CreaturePhysicsFootOffset = 1.1803f;

    /// <summary>
    /// Applies map-NPC COID policy (global + high range) used by <see cref="SpawnCreature"/>.
    /// Fixes the client crash 0x005D262A on map transfer (local COIDs collided with client map-object TFIDs).
    /// </summary>
    internal static void AssignMapNpcIdentity(Creature creature, ref long localCoidCounter)
    {
        ArgumentNullException.ThrowIfNull(creature);
        var objectId = MapNpcIdentity.AllocateCoid(ref localCoidCounter);
        creature.SetCoid(objectId.Coid, objectId.Global);
    }

    /// <summary>Clamps a literal spawn level into the valid byte range (1..255). Used by tests / non-enhanced paths.</summary>
    internal static byte CalculateSpawnLevel(int baseLevel, int levelOffset)
    {
        var calculatedLevel = baseLevel + levelOffset;
        return (byte)Math.Max(1, Math.Min(255, calculatedLevel));
    }

    /// <summary>
    /// Elevates static interactive NPCs (IsNPC != 0) so the body origin sits above terrain. The client ghost
    /// path (GhostCreature::unpackUpdate @0x5d2e40) applies server XYZ verbatim with NO terrain snap, so we
    /// replicate the client's CreateCreature FlyingHeight + foot-offset math server-side. Combat mobs (IsNPC==0)
    /// are returned unchanged. See Documentation/NPC_SPAWN_HEIGHT.md.
    /// </summary>
    internal static Vector3 ApplyStaticNpcSpawnHeight(
        Vector3 spawnPosition,
        CreatureSpecific creatureSpecific,
        string physicsName)
    {
        if (creatureSpecific == null || creatureSpecific.IsNPC == 0)
            return spawnPosition;

        var scale = creatureSpecific.PhysicsScale;
        if (scale <= 0f || !float.IsFinite(scale))
            scale = 1f;

        var y = spawnPosition.Y
            + creatureSpecific.FlyingHeight
            + ResolvePhysicsFootOffset(physicsName) * scale;

        return new Vector3(spawnPosition.X, y, spawnPosition.Z);
    }

    /// <summary>Foot offset for known physics bodies. Interactive NPCs almost always use "creature" (or empty).</summary>
    internal static float ResolvePhysicsFootOffset(string physicsName)
    {
        if (string.IsNullOrWhiteSpace(physicsName))
            return CreaturePhysicsFootOffset;

        if (physicsName.Equals("creature", StringComparison.OrdinalIgnoreCase) ||
            physicsName.Equals("humanoid", StringComparison.OrdinalIgnoreCase))
            return CreaturePhysicsFootOffset;

        return 0f;
    }

    private Creature SpawnCreature(int cbid, SpawnPointTemplate.SpawnList spawnList, int slot)
    {
        // TODO: faction of the creature should be the faction of the spawnpoint?

        var creature = new Creature();
        // Global=true + high COID range (MapNpcIdentity): fixes client crash 0x005D262A on map transfer.
        var counter = Map.LocalCoidCounter;
        AssignMapNpcIdentity(creature, ref counter);
        Map.LocalCoidCounter = counter;
        creature.LoadCloneBase(cbid);
        creature.SetupCBFields();
        creature.SpawnSlot = slot;

        // Base spawn position, scattered within Radius so a slot's multiple creatures don't stack.
        var spawnPos = ScatterPosition();

        // Resolve creature level + enhancement (tCreatureEnhancement tier system).
        var cloneBaseCreature = creature.CloneBaseObject as CloneBases.CloneBaseCreature;
        if (cloneBaseCreature != null)
        {
            var baseLevel = cloneBaseCreature.CreatureSpecific.BaseLevel;
            // LevelOffset is a SIGNED enhancement-TIER selector into tCreatureEnhancement, NOT a literal
            // level add (client CVOGCreatureGenerator::GenerateCreature @0x568670 -> SelectRandomEnhancement
            // @0x5685e0, a multimap keyed by sinLevelAdjust). As a signed byte: 0 = no enhancement, +1..+8 =
            // normal tiers, +100..+105 = the ELITE/champion band, -1..-8 (= 255..248) = weaker tiers.
            var tier = (sbyte)spawnList.LevelOffset;
            var enhancement = tier != 0
                ? AssetManager.Instance.SelectRandomEnhancement(tier, System.Random.Shared)
                : null;

            if (enhancement != null)
                creature.ApplyEnhancement(enhancement, baseLevel); // level/HP/attributes/elite/treasure
            else
            {
                // No enhancement (tier 0 or an unauthored tier) — stay at base level (never SetLevel(999999)).
                creature.Level = (byte)Math.Max(1, Math.Min(255, (int)baseLevel));
                creature.ScaleHealthForLevel((byte)baseLevel);
            }

            // Static interactive NPCs need a server-supplied corrected Y (client ghost-apply does NOT snap).
            creature.Position = ApplyStaticNpcSpawnHeight(
                spawnPos,
                cloneBaseCreature.CreatureSpecific,
                cloneBaseCreature.SimpleObjectSpecific.PhysicsName);
        }
        else
        {
            creature.Level = 1;
            creature.Position = spawnPos;
            Logger.WriteLog(LogType.Error, $"SpawnPoint.SpawnCreature: Creature CBID={cbid} is not a CloneBaseCreature, defaulting to level 1");
        }

        creature.Layer = Layer;
        creature.Rotation = Rotation;
        creature.SpawnOwner = ObjectId.Coid;
        creature.SetMap(Map);
        creature.CreateGhost();

        // Stream the (height-corrected) position for ALL creatures: the client ghost path applies server XYZ
        // verbatim and never self-terrain-places, so omitting PositionMask leaves NPCs at their create default.
        creature.Ghost?.SetMaskBits(GhostObject.PositionMask);

        return creature;
    }

    /// <summary>A random point within the spawn point's Radius so a slot's multiple creatures don't stack on
    /// one spot (matters for non-NPC creatures that carry a server PositionMask). Exact position if Radius 0.</summary>
    private Vector3 ScatterPosition()
    {
        var r = Template.Radius;
        if (r <= 0f)
            return Position;

        var angle = System.Random.Shared.NextDouble() * 2.0 * System.Math.PI;
        var dist = System.Random.Shared.NextDouble() * r;
        return new Vector3(
            Position.X + (float)(System.Math.Cos(angle) * dist),
            Position.Y,
            Position.Z + (float)(System.Math.Sin(angle) * dist));
    }

    private Vehicle SpawnVehicle(int cbid)
    {
        var vehicle = new Vehicle();
        vehicle.SetCoid(Map.LocalCoidCounter++, false);
        vehicle.LoadCloneBase(cbid);
        vehicle.SetupCBFields();
        vehicle.Layer = Layer;
        vehicle.Position = Position;
        vehicle.Rotation = Rotation;
        vehicle.SetMap(Map);
        vehicle.CreateGhost();

        return vehicle;
    }
}
