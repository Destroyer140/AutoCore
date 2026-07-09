namespace AutoCore.Game.Entities;

using AutoCore.Game.Constants;
using AutoCore.Game.CloneBases;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Managers;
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

    private Creature SpawnCreature(int cbid, SpawnPointTemplate.SpawnList spawnList, int slot)
    {
        // TODO: faction of the creature should be the faction of the spawnpoint?

        var creature = new Creature();
        creature.SetCoid(Map.LocalCoidCounter++, false);
        creature.LoadCloneBase(cbid);
        creature.SetupCBFields();
        creature.SpawnSlot = slot;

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
        }
        else
        {
            creature.Level = 1;
            Logger.WriteLog(LogType.Error, $"SpawnPoint.SpawnCreature: Creature CBID={cbid} is not a CloneBaseCreature, defaulting to level 1");
        }

        creature.Layer = Layer;
        creature.Position = ScatterPosition();
        creature.Rotation = Rotation;
        creature.SpawnOwner = ObjectId.Coid;
        creature.SetMap(Map);
        creature.CreateGhost();

        var cloneNpc = cloneBaseCreature?.CreatureSpecific?.IsNPC ?? 0;
        // NPCs: omit PositionMask so the client snaps feet via SpawnOwner + map terrain (authoritative).
        // Pushing server Y overrides client terrain placement and causes "in concrete" on uneven pads.
        if (cloneNpc == 0)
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
