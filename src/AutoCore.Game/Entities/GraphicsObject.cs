using AutoCore.Game.Managers;
using AutoCore.Game.TNL.Ghost;

namespace AutoCore.Game.Entities;

public enum GraphicsObjectType
{
    GraphicsPhysics,
    Graphics
}

public class GraphicsObject : ClonedObjectBase
{
    public GraphicsObjectType ObjectType { get; }

    public GraphicsObject(GraphicsObjectType objectType)
    {
        ObjectType = objectType;
    }

    // Mutable HP for demolishable world objects (fences, rails, ruins, barrels...). Static scenery keeps
    // its clonebase MaxHitPoint (never damaged). Lazily inits to MaxHitPoint on first damage.
    private int? _hp;
    public override int GetCurrentHP() => _hp ?? CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;
    public override int GetMaximumHP() => CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;
    public override int GetBareTeamFaction() => Faction;

    // SimpleObjectSpecific.Flags bit meanings — VERIFIED from the client tSimpleObject SQL schema
    // (FUN_007e59d0 parser) + anchored against map-707 object data (2026-07-05 RE):
    //   bit0  0x0001 Collidable        bit1  0x0002 Fixed (immovable structure)
    //   bit2  0x0004 HasAnimation      bit5  0x0020 InvisibleObject
    //   bit12 0x1000 IsInvincible      bit13 0x2000 IsLootable
    private const short FlagFixed = 0x0002;
    private const short FlagInvisible = 0x0020;
    private const short FlagInvincible = 0x1000;
    private const short FlagLootable = 0x2000;

    /// <summary>
    /// A destructible world PROP (barrels, doors, crates, vehicle husks, wrecked cars, dumpsters…) that
    /// weapon fire may destroy. Verified against map-707 flag data:
    ///   - GetType()==GraphicsObject + GraphicsPhysics: exclude functional subclasses (Trigger/Store/…)
    ///     and non-physics graphics (v198).
    ///   - NOT Invincible (bit12): excludes Rubble/Rock/protected (was the only v198 check).
    ///   - NOT Invisible (bit5): excludes FX emitters (Sparklies/steam/Static Discharge) — these were the
    ///     "shooting invisible objects" hits.
    ///   - MaxHitPoint > 0.
    ///   - (NOT Fixed) OR Lootable: the key filter. FIXED structures — Wall, Housing, Caverncolumn (stone
    ///     pillars), Warehouse, Gas Station, Ramp, Skyscraper, Factory, the Condenser — are NOT freely
    ///     weapon-destroyable (flags 0x0003 = the ~2339 false positives that were popping). Dynamic props
    ///     (Fixed clear) always break; Fixed-but-Lootable (Crates, Semi Trailer) still break.
    /// Mission-kill targets (e.g. the Malfunctioning Condenser, a fixed structure) still break via
    /// NpcInteractHandler.IsKillObjectiveTarget when they're the active objective — NOT via this predicate.
    /// </summary>
    public bool IsDemolishable
    {
        get
        {
            if (GetType() != typeof(GraphicsObject) || ObjectType != GraphicsObjectType.GraphicsPhysics || CloneBaseObject == null)
                return false;

            var flags = CloneBaseObject.SimpleObjectSpecific.Flags;
            if ((flags & FlagInvincible) != 0) return false;   // bit12 (Rubble/Rock/static walls/damage-pieces)
            if ((flags & FlagInvisible) != 0) return false;     // bit5 (Sparklies/steam FX)
            if (CloneBaseObject.SimpleObjectSpecific.MaxHitPoint <= 0) return false;

            // NEUTRAL (faction 0) objects are PROTECTED structures, not free-fire targets. RE 2026-07-07: the
            // client's cone gate IsEnemy (CVOGEntity_IsHostileTo @0x5c9450) is a faction test via GetTeamFaction
            // (@0x5c84e0) — a neutral object is never an enemy, so weapons can't target it. Validated with
            // tools/NpcLevelScan --factionscan 707: the ONLY faction-0 prop the heuristic below would demolish is
            // the 'Wall' (CBID 2502) — the boost-ramp/ceiling structure that was wrongly crumbling under fire —
            // while EVERY legit breakable (barrels, crates, fences, vehicle husks, stalagmites, cave columns, ...)
            // is faction -1. Faction-0 mission objects (e.g. the Condenser) only become killable via a reaction
            // that flips their faction, and are handled by NpcInteractHandler.IsKillObjectiveTarget, not here.
            if (CloneBaseObject.SimpleObjectSpecific.Faction == 0) return false;

            // MASS is one discriminator (verified against map-707 clonebase data, 2026-07-05):
            //   Mass > 0  => the object has a DYNAMIC physics body → it can crumble/scatter debris. This is
            //               the authentic breakable set: barrels, vehicle husks, crates, dumpsters, wrecked
            //               cars, dynamic fences (mass 1-25), destructible/fallen skyscraper *ruins*.
            //   Mass == 0 => usually a static collision-only HARD structure with no crumble animation —
            //               Warehouse, Factory, plain Housing, Ramp, the Malfunctioning Condenser.
            // This fixes the v207 regression that keyed on the Fixed flag (fences are Fixed too).
            // Lootable containers break regardless of mass.
            if (CloneBaseObject.SimpleObjectSpecific.Mass > 0f || (flags & FlagLootable) != 0)
                return true;

            // CRUMBLE MESH is the second, more precise discriminator (physics.glm RE, 2026-07-06): some
            // Mass==0 objects are NOT static hard structures - they have authored numbered broken-piece
            // meshes ("..._pt01"/"..._part01"...) in physics.glm, meaning the client itself has debris/
            // crumble data for them even though they're collision-fixed (Caverncolumn/stalagmite stone
            // pillars, traffic/street light posts, and even some "hard" buildings like the military bunker
            // and human-housing variants that were legitimately meant to be destructible - confirming the
            // "non-zero chance the RE is legitimately destroyable bunkers" hunch). Plain Housing/Warehouse/
            // Factory/Ramp/Condenser have no piece meshes and remain excluded.
            return AssetManager.Instance.HasCrumbleMesh(CloneBaseObject.SimpleObjectSpecific.PhysicsName);
        }
    }

    public override int TakeDamage(int damage)
    {
        var cur = GetCurrentHP();
        var actual = System.Math.Clamp(damage, 0, cur);
        _hp = cur - actual;
        return actual;
    }

    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostObject();
        Ghost.SetParent(this);
    }
}
