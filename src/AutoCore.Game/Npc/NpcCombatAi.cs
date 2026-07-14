namespace AutoCore.Game.Npc;

using System.Collections.Generic;
using AutoCore.Game.CloneBases;
using AutoCore.Game.CloneBases.Specifics;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL.Ghost;

/// <summary>
/// Server-side combat brain for a single NPC vehicle/creature (client parity
/// <c>CVOGHBAIDriver_DoLogic</c>, NPC.md §10). Mirrors the retail state machine:
/// <list type="bullet">
///   <item><b>IdlePatrol</b> — throttled aggro scan of the spatial grid; on a hostile hit, latch
///   the target and enter Engage. Steers home while <see cref="NpcAiState.ReturningHome"/> is set.</item>
///   <item><b>Engage</b> — close toward weapon range; after the profile's flee/engage timer, drop
///   into Combat. Also the wire state used while fleeing (client circling visual).</item>
///   <item><b>Combat</b> — pursue when out of range, otherwise raise the firing bit for the equipped
///   weapon and reuse the player combat pipeline (<see cref="Vehicle.ProcessCombatIfFiring"/>). Once
///   HP drops to the profile's flee band the NPC breaks off and runs home (val1–val4).</item>
/// </list>
/// The aggro scan is throttled to <see cref="ScanIntervalMs"/> (staggered by coid); pursuit
/// movement runs every tick. Faction decisions funnel through <see cref="FactionHostility"/>.
/// </summary>
public static class NpcCombatAi
{
    /// <summary>Minimum leash radius (world units) regardless of the NPC's patrol distance.</summary>
    internal const float LeashRadius = 80f;

    /// <summary>Aggro scan cadence per NPC (ms); staggered across NPCs by coid.</summary>
    internal const long ScanIntervalMs = 500;

    /// <summary>Fallback aggro radius when neither clonebase vision/hearing nor a help range exists.</summary>
    internal const float DefaultAggroRange = 50f;

    /// <summary>Engage closes to this fraction of the weapon's max range before opening fire.</summary>
    private const float EngageCloseFactor = 0.8f;

    /// <summary>
    /// Minimum XZ stop distance from the target (world units, ≈ a vehicle collision radius). Floors the
    /// weapon-range standoff (<see cref="StandoffDistance"/>) so a short-range — or frozen-Y — NPC parks
    /// at a firing distance instead of driving into the target's exact center (the ramming fix).
    /// </summary>
    private const float MinStandoff = 14f;

    /// <summary>A CREATURE (on-foot NPC) holds at this fraction of its own attack range before striking.</summary>
    private const float CreatureCloseFactor = 0.8f;

    /// <summary>
    /// Melee-contact stop distance (world units) for a creature: below the vehicle <see cref="MinStandoff"/>
    /// (14) so a melee mob can actually close and land hits, but non-zero so it stops OFF the target's
    /// exact center (hits land off-center → no ram-through / no ram-kill regression).
    /// </summary>
    private const float MeleeContactFloor = 5f;

    /// <summary>Distance (world units) at which a returning NPC is considered "home" and resumes patrol.</summary>
    private const float ResumePathRadius = 5f;

    private static readonly List<ClonedObjectBase> ScanBuffer = new();

    /// <summary>
    /// Uniform [0,1) source for the call-for-help roll. Injected so tests are deterministic;
    /// defaults to the shared thread-safe RNG.
    /// </summary>
    internal static System.Func<float> Rng = DefaultRng;

    private static float DefaultRng() => System.Random.Shared.NextSingle();

    /// <summary>Restores the default RNG between tests.</summary>
    internal static void ResetRngForTests() => Rng = DefaultRng;

    /// <summary>Advances one NPC's combat AI for this tick. No-op for non-NPC/corpse entities.</summary>
    public static void Tick(SectorMap map, ClonedObjectBase entity, long nowMs, float dt)
    {
        if (map == null || entity == null || entity.IsCorpse)
            return;

        var npcAi = GetNpcAi(entity);
        if (npcAi == null)
            return;

        // Resolve this tick's leash/return anchor once (nearest path point for a path NPC, else spawn)
        // so TryLeash / TickIdle / TickFlee all steer to the same target without re-querying the map.
        var (anchor, isPath) = ResolveReturnAnchor(map, entity, npcAi);
        npcAi.ReturnAnchor = anchor;
        npcAi.HasPathAnchor = isPath;
        npcAi.PursuingThisTick = false; // set only when a combat branch lunges toward the target

        // Flee lifecycle runs ahead of the state switch: while the latch holds we run home; at
        // expiry we either re-engage (recovered ≥ val4) or re-extend the latch and keep fleeing.
        if (npcAi.FleeUntilMs > 0 && TickFleeLifecycle(entity, npcAi, nowMs, dt))
            return;

        switch (npcAi.CombatState)
        {
            case HBAICombatState.IdlePatrol:
                TickIdle(map, entity, npcAi, nowMs, dt);
                break;
            case HBAICombatState.Engage:
                TickEngage(entity, npcAi, nowMs, dt);
                break;
            case HBAICombatState.Combat:
                TickCombat(entity, npcAi, nowMs, dt);
                break;
        }
    }

    private static void TickIdle(SectorMap map, ClonedObjectBase entity, NpcAiState npcAi, long nowMs, float dt)
    {
        // Walk back to the anchor before re-scanning, to avoid oscillating on a target that leashed us.
        if (npcAi.ReturningHome)
        {
            if (entity.Position.Dist(npcAi.ReturnAnchor) <= ResumePathRadius)
                npcAi.ReturningHome = false;
            else
            {
                SteerToward(entity, npcAi.ReturnAnchor, NpcTicker.ResolveSpeed(entity), dt);
                return;
            }
        }

        // Combat AI only engages on field maps — towns are safe zones.
        if (map.MapData.ContinentObject.IsTown)
            return;

        if (!AggroScanDue(entity, npcAi, nowMs))
            return;
        StampScan(entity, npcAi, nowMs);

        var target = AcquireTarget(map, entity);
        if (target == null)
            return;

        entity.SetTargetObject(target);
        npcAi.EngageStartedMs = nowMs;
        npcAi.HelpCalled = false;
        SetCombatState(entity, HBAICombatState.Engage);
        TryCallForHelp(entity, npcAi, target, nowMs);
    }

    private static void TickEngage(ClonedObjectBase entity, NpcAiState npcAi, long nowMs, float dt)
    {
        if (TargetLost(entity) || LeashOrDrop(entity, npcAi))
            return;

        var target = entity.Target;
        var (_, weapon) = SelectFiringWeapon(entity);
        // Attacker-aware standoff (Fix 2 + creature attacks): a creature uses its own AttackRange, a
        // vehicle its weapon range. XZ-only so a frozen-Y height gap can't inflate the distance and keep
        // the NPC driving into the target's center.
        var range = EngagementRange(entity, weapon);
        var closed = entity.Position.DistXZ(target.Position) <= StandoffDistance(entity, range);

        CombatMove(entity, npcAi, target.Position, atRange: closed, dt);

        // After the profile's flee/engage timer, commit to Combat (where flee evaluation runs).
        var timerMs = npcAi.Profile?.ValFleeOrEngageTimerMs ?? 0f;
        if (nowMs - npcAi.EngageStartedMs >= (long)timerMs)
            SetCombatState(entity, HBAICombatState.Combat);
    }

    private static void TickCombat(ClonedObjectBase entity, NpcAiState npcAi, long nowMs, float dt)
    {
        if (TargetLost(entity) || LeashOrDrop(entity, npcAi))
            return;

        // Wounded past the flee band: break off and run home (the timer already elapsed to reach Combat).
        if (ShouldFlee(entity, npcAi))
        {
            EnterFlee(entity, npcAi, nowMs);
            return;
        }

        var target = entity.Target;
        var (bit, weapon) = SelectFiringWeapon(entity);
        // Attacker-aware range: a creature strikes at its AttackRange, a vehicle at its weapon range.
        // XZ-only (Fix 2): a frozen-Y height gap on sloped terrain must not inflate the distance past the
        // range (which used to defeat the standoff so the NPC closed into the target).
        var range = EngagementRange(entity, weapon);
        var distXZ = entity.Position.DistXZ(target.Position);
        var inRange = range <= 0f || distXZ <= range;               // can reach -> may fire/strike
        var atStandoff = distXZ <= StandoffDistance(entity, range);  // close enough -> stop moving & hold

        // Fire/strike when the target is in range — independent of movement (client parity: FireWeapons
        // runs every tick with a may-fire flag, not gated on whether the NPC also pursued this tick).
        if (entity is Vehicle vehicle && weapon != null && inRange)
        {
            vehicle.SetTargetObject(target);
            vehicle.Firing = bit;
            vehicle.ProcessCombatIfFiring();
        }
        else if (entity is Creature creature && inRange && NpcEngineToggle.Enabled)
        {
            // On-foot creature (99% of enemies): no firing bit / weapon — deal its melee/ranged attack
            // directly (cooldown-gated inside). Gated on the engine master so it bails with the levers.
            creature.TryAttack(target, nowMs);
        }
        else
        {
            CeaseFire(entity);
        }

        // Stop closing at the standoff (not at rangeMax): the NPC holds at a firing distance and shoots
        // instead of overlapping the target's center. Between standoff and rangeMax it fires while closing.
        CombatMove(entity, npcAi, target.Position, atRange: atStandoff, dt);
    }

    /// <summary>
    /// Combat movement. A pathless NPC closes on its target when out of range (spawn leash already
    /// bounds it). A path NPC lunges toward the target only while still near its path and the target is
    /// off-range-but-reachable; otherwise it leaves movement to <see cref="NpcTicker"/> so it rides /
    /// returns to its route (client 005d6e80 pursue-vs-return-to-waypoint tether). Sets
    /// <see cref="NpcAiState.PursuingThisTick"/> when it steers, so the path follower stands down.
    /// </summary>
    private static void CombatMove(ClonedObjectBase entity, NpcAiState npcAi, Vector3 targetPos, bool atRange, float dt)
    {
        if (!npcAi.HasPathAnchor)
        {
            if (!atRange)
                SteerToward(entity, targetPos, NpcTicker.ResolveSpeed(entity), dt);
            return;
        }

        var tether = System.Math.Max(GetPatrolDistance(entity), LeashRadius);
        // XZ-only (Fix 2): the anchor's frozen spawn/path Y vs the NPC's pursuit Y must not read as strayed.
        var strayed = entity.Position.DistXZ(npcAi.ReturnAnchor) > tether;
        if (!atRange && !strayed)
        {
            SteerToward(entity, targetPos, NpcTicker.ResolveSpeed(entity), dt);
            npcAi.PursuingThisTick = true;
        }
    }

    /// <summary>True when the current target is gone/dead; resets the NPC to a homing IdlePatrol.</summary>
    private static bool TargetLost(ClonedObjectBase entity)
    {
        var target = entity.Target;
        if (target != null && !target.IsCorpse && target.Map != null)
            return false;

        Disengage(entity, GetNpcAi(entity));
        return true;
    }

    /// <summary>
    /// This tick's leash/return anchor: the nearest point on the active path for a path-following NPC
    /// (CoidCurrentPath &gt; 0 with a resolvable, non-empty path), otherwise the spawn
    /// <see cref="NpcAiState.HomePosition"/>. Mirrors the client 005d6e80 waypoint <c>+0x52</c> branch,
    /// where a path NPC returns to its waypoint and only a pathless NPC leashes to spawn.
    /// </summary>
    private static (Vector3 Anchor, bool IsPath) ResolveReturnAnchor(SectorMap map, ClonedObjectBase entity, NpcAiState npcAi)
    {
        var coid = NpcTicker.GetPathCoid(entity);
        if (coid > 0 && map.TryGetMapPath(coid, out var path) && path.Points.Count > 0)
            return (NpcPathFollower.NearestPoint(entity.Position, path), true);

        return (npcAi.HomePosition, false);
    }

    /// <summary>
    /// Decides whether the NPC breaks off this tick. A <b>pathless</b> NPC leashes to spawn once dragged
    /// past <c>max(patrol, LeashRadius)</c> from home (client 005d6e80). A <b>path</b> NPC never leashes
    /// on distance — it stays tethered to its route and keeps its target (client parity: the aggro list
    /// is only pruned when the target leaves perception), so it disengages only when the target escapes
    /// its aggro/vision range. Either way <see cref="Disengage"/> routes it back to its anchor.
    /// </summary>
    private static bool LeashOrDrop(ClonedObjectBase entity, NpcAiState npcAi)
    {
        if (!npcAi.HasPathAnchor)
        {
            var leash = System.Math.Max(GetPatrolDistance(entity), LeashRadius);
            // XZ-only (Fix 2): match the XZ aggro/standoff basis so a Y drift can't trigger a false leash.
            if (entity.Position.DistXZ(npcAi.ReturnAnchor) <= leash)
                return false;

            Disengage(entity, npcAi);
            return true;
        }

        var target = entity.Target;
        if (target == null || entity.Position.DistXZ(target.Position) <= ResolveAggroRange(entity, npcAi))
            return false;

        Disengage(entity, npcAi);
        return true;
    }

    private static void Disengage(ClonedObjectBase entity, NpcAiState npcAi)
    {
        CeaseFire(entity);
        entity.SetTargetObject(null);
        if (npcAi != null)
        {
            npcAi.ReturningHome = true;
            npcAi.FleeUntilMs = 0;
            // Path NPC: drop the cursor so NpcPathFollower.Step re-latches to the nearest node when
            // patrol resumes at the anchor (the point we are walking back to), not the stale index.
            if (npcAi.HasPathAnchor)
                npcAi.PathIndex = -1;
        }
        SetCombatState(entity, HBAICombatState.IdlePatrol);
    }

    private static void CeaseFire(ClonedObjectBase entity)
    {
        if (entity is Vehicle vehicle)
            vehicle.Firing = 0;
    }

    // ----- flee (val1–val4) -----------------------------------------------------------------

    /// <summary>
    /// Runs the flee latch each tick before the state switch. Returns <c>true</c> when it fully
    /// handled the tick (caller returns): while <see cref="NpcAiState.FleeUntilMs"/> holds the NPC
    /// runs home; on expiry it re-engages if it has genuinely recovered (past both <c>val4</c> and its
    /// own flee band, returning <c>false</c> so the Combat branch runs), otherwise it de-aggros ONCE
    /// (drops the target and resumes patrol) rather than looping forever — see Fix 4 body comment. Zero-
    /// val profiles never enter this path because <see cref="EnterFlee"/> is gated by the single
    /// <see cref="ShouldFlee"/> predicate.
    /// </summary>
    private static bool TickFleeLifecycle(ClonedObjectBase entity, NpcAiState npcAi, long nowMs, float dt)
    {
        if (nowMs < npcAi.FleeUntilMs)
        {
            TickFlee(entity, npcAi, dt);
            return true;
        }

        // Flee window elapsed. NPCs have NO HP regen, so re-running the flee band every val1 ms is
        // deterministic and loops forever: re-extending the latch = permanent flee, and re-engaging just
        // re-trips the flee band = peel-to-spawn/return oscillation (Fix 4). Break the loop. Re-engage only
        // if the NPC has genuinely recovered past BOTH the re-engage threshold (val4) AND its own flee band
        // (so it won't immediately re-flee) — which a no-regen NPC never does; otherwise DE-AGGRO cleanly
        // ONCE (drop the target, walk home, resume patrol) instead of oscillating.
        var reengage = npcAi.Profile?.ValReengageThreshold ?? 0f;
        if (HpRatio(entity) >= reengage && !ShouldFlee(entity, npcAi))
        {
            npcAi.FleeUntilMs = 0;
            SetCombatState(entity, HBAICombatState.Combat);
            return false;
        }

        Disengage(entity, npcAi);
        return true;
    }

    /// <summary>
    /// Single flee predicate (NPC.md Risk 8): flee once HP has dropped to the profile's flee band,
    /// taken as the larger of the secondary (val2) and primary (val3) bands. Retail "never flee"
    /// rows zero val1–3, giving a 0 threshold that a live NPC's positive HP ratio never meets.
    /// </summary>
    private static bool ShouldFlee(ClonedObjectBase entity, NpcAiState npcAi)
    {
        var profile = npcAi.Profile;
        if (profile == null)
            return false;

        var threshold = System.Math.Max(profile.ValFleeHpSecondary, profile.ValFleeHpOrChance);
        return HpRatio(entity) <= threshold;
    }

    /// <summary>Latches the flee timer, ceases fire, and pins the wire state to Engage (client circling).</summary>
    private static void EnterFlee(ClonedObjectBase entity, NpcAiState npcAi, long nowMs)
    {
        npcAi.FleeUntilMs = nowMs + (long)(npcAi.Profile?.ValFleeOrEngageTimerMs ?? 0f);
        CeaseFire(entity);
        SetCombatState(entity, HBAICombatState.Engage);
    }

    /// <summary>Guns silent, run back toward the return anchor (nearest path point or spawn).</summary>
    private static void TickFlee(ClonedObjectBase entity, NpcAiState npcAi, float dt)
    {
        CeaseFire(entity);
        SteerToward(entity, npcAi.ReturnAnchor, NpcTicker.ResolveSpeed(entity), dt);
    }

    /// <summary>Current-to-maximum HP ratio; 1.0 when max HP is unknown (never forces a flee).</summary>
    private static float HpRatio(ClonedObjectBase entity)
    {
        var max = entity.GetMaximumHP();
        return max > 0 ? (float)entity.GetCurrentHP() / max : 1f;
    }

    // ----- damage aggro + call-for-help (val5–val7) -----------------------------------------

    /// <summary>
    /// Hook fired when <paramref name="entity"/> takes real damage from <paramref name="attacker"/>
    /// (<see cref="Entities.ClonedObjectBase.TakeDamage(int, Entities.ClonedObjectBase)"/>). An idle
    /// NPC latches onto its attacker immediately, bypassing the vision scan (aggro-list parity), and
    /// either path attempts a one-time call for help.
    /// </summary>
    internal static void OnDamaged(ClonedObjectBase entity, ClonedObjectBase attacker)
    {
        if (entity == null || attacker == null || entity.IsCorpse)
            return;

        var npcAi = GetNpcAi(entity);
        if (npcAi == null)
            return;

        var nowMs = System.Environment.TickCount64;

        if (npcAi.CombatState == HBAICombatState.IdlePatrol && entity.Target == null)
        {
            entity.SetTargetObject(attacker);
            npcAi.EngageStartedMs = nowMs;
            npcAi.ReturningHome = false;
            npcAi.HelpCalled = false;
            SetCombatState(entity, HBAICombatState.Engage);
        }

        TryCallForHelp(entity, npcAi, attacker, nowMs);
    }

    /// <summary>
    /// Once per engagement, rolls <c>val6</c> against the profile's help chance and, on success,
    /// spreads server-authoritative aggro (target + Engage) to same-faction idle NPCs within
    /// <c>val7</c>. Returns without touching <see cref="NpcAiState.HelpCalled"/> when help is disabled
    /// so a help-off profile never consumes its single roll; no help packet is emitted (NPC.md defers
    /// the client shout).
    /// </summary>
    private static void TryCallForHelp(ClonedObjectBase entity, NpcAiState npcAi, ClonedObjectBase attacker, long nowMs)
    {
        if (npcAi.HelpCalled || attacker == null)
            return;

        var profile = npcAi.Profile;
        if (profile == null || profile.ValHelpEnabled <= 0f || profile.ValHelpRange <= 0f)
            return;

        var map = entity.Map;
        if (map == null)
            return;

        npcAi.HelpCalled = true; // consume the one roll whether or not it lands
        if (Rng() >= profile.ValHelpChance)
            return;

        var myFaction = entity.GetIDFaction();
        map.Grid.QueryRadius(entity.Position, profile.ValHelpRange, ScanBuffer);

        foreach (var ally in ScanBuffer)
        {
            if (ReferenceEquals(ally, entity) || ally.IsCorpse)
                continue;
            if (ally.GetIDFaction() != myFaction)
                continue;

            var allyAi = GetNpcAi(ally);
            if (allyAi == null || allyAi.CombatState != HBAICombatState.IdlePatrol || ally.Target != null)
                continue;

            ally.SetTargetObject(attacker);
            allyAi.EngageStartedMs = nowMs;
            allyAi.HelpCalled = false;
            SetCombatState(ally, HBAICombatState.Engage);
        }
    }

    /// <summary>Finds the nearest hostile, targetable candidate within the NPC's aggro radius.</summary>
    private static ClonedObjectBase AcquireTarget(SectorMap map, ClonedObjectBase entity)
    {
        var range = ResolveAggroRange(entity, GetNpcAi(entity));
        map.Grid.QueryRadius(entity.Position, range, ScanBuffer);

        var myFaction = entity.GetIDFaction();
        ClonedObjectBase best = null;
        var bestSq = float.MaxValue;

        foreach (var candidate in ScanBuffer)
        {
            if (ReferenceEquals(candidate, entity) || candidate.IsCorpse || candidate.IsInvincible)
                continue;
            if (!IsAggroCandidate(candidate))
                continue;
            if (!FactionHostility.IsHostile(myFaction, candidate.GetIDFaction()))
                continue;

            var sq = entity.Position.DistSq(candidate.Position);
            if (sq < bestSq)
            {
                bestSq = sq;
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>Candidates are connected player vehicles or other live NPC AI entities.</summary>
    private static bool IsAggroCandidate(ClonedObjectBase candidate)
    {
        if (candidate is Vehicle vehicle && vehicle.GetSuperCharacter(false)?.OwningConnection != null)
            return true;

        return GetNpcAi(candidate) != null;
    }

    /// <summary>
    /// Aggro radius = max(vision, hearing) from the driver (vehicles) or the creature's own
    /// clonebase; falls back to the AI profile's help range, then <see cref="DefaultAggroRange"/>.
    /// </summary>
    private static float ResolveAggroRange(ClonedObjectBase entity, NpcAiState npcAi)
    {
        var spec = ResolveCreatureSpecific(entity);
        var senses = spec != null ? System.Math.Max(spec.VisionRange, spec.HearingRange) : 0f;
        if (senses > 0f)
            return senses;

        var help = npcAi?.Profile?.ValHelpRange ?? 0f;
        return help > 0f ? help : DefaultAggroRange;
    }

    private static CreatureSpecific ResolveCreatureSpecific(ClonedObjectBase entity)
    {
        var source = entity switch
        {
            Vehicle vehicle => vehicle.Owner?.GetAsCreature(),
            Creature creature => creature,
            _ => null,
        };

        return (source?.CloneBaseObject as CloneBaseCreature)?.CreatureSpecific;
    }

    /// <summary>Firing bit + weapon for the highest-priority equipped slot (front, then turret, then rear).</summary>
    private static (byte Bit, Weapon Weapon) SelectFiringWeapon(ClonedObjectBase entity)
    {
        if (entity is not Vehicle vehicle)
            return (0, null);

        if (vehicle.WeaponFront != null)
            return (1, vehicle.WeaponFront);
        if (vehicle.WeaponTurret != null)
            return (2, vehicle.WeaponTurret);
        if (vehicle.WeaponRear != null)
            return (4, vehicle.WeaponRear);

        return (0, null);
    }

    private static float WeaponRangeMax(Weapon weapon)
    {
        return weapon?.CloneBaseWeapon?.WeaponSpecific.RangeMax ?? 0f;
    }

    /// <summary>
    /// The attacker's own engagement (firing/striking) range: a CREATURE strikes at its
    /// <see cref="Creature.AttackRange"/> (melee ≈ contact, ranged ≈ its skill range); a VEHICLE reaches
    /// at its equipped weapon's max range. Drives the inRange fire test in <see cref="TickCombat"/> — a
    /// creature's AttackRange is always &gt; 0 (EnsureAttackProfile), so inRange isn't trivially true.
    /// </summary>
    internal static float EngagementRange(ClonedObjectBase entity, Weapon weapon)
        => entity is Creature creature ? creature.EngagementAttackRange : WeaponRangeMax(weapon);

    /// <summary>
    /// XZ standoff the attacker holds from its target. A CREATURE closes to
    /// <see cref="CreatureCloseFactor"/> of its attack range, floored at <see cref="MeleeContactFloor"/>
    /// (5) — so a melee mob parks just off the target's center and lands hits (well inside the 14u vehicle
    /// floor that used to hold it too far). A VEHICLE holds at <see cref="EngageCloseFactor"/> of weapon
    /// range floored at <see cref="MinStandoff"/> (14), the anti-ram firing distance. Compared XZ-only so a
    /// frozen-Y height gap can't inflate the distance and defeat the standoff.
    /// </summary>
    internal static float StandoffDistance(ClonedObjectBase entity, float range)
        => entity is Creature
            ? System.Math.Max(range * CreatureCloseFactor, MeleeContactFloor)
            : System.Math.Max(range * EngageCloseFactor, MinStandoff);

    private static float GetPatrolDistance(ClonedObjectBase entity) => entity switch
    {
        Vehicle vehicle => vehicle.PatrolDistance,
        Creature creature => creature.PatrolDistance,
        _ => 0f,
    };

    /// <summary>Steers <paramref name="entity"/> toward <paramref name="targetPos"/> by one tick's travel.</summary>
    private static void SteerToward(ClonedObjectBase entity, Vector3 targetPos, float speed, float dt)
    {
        if (speed <= 0f || dt <= 0f)
            return;

        var dx = targetPos.X - entity.Position.X;
        var dz = targetPos.Z - entity.Position.Z;
        var dist = (float)System.Math.Sqrt((dx * dx) + (dz * dz));
        if (dist <= 0f)
            return;

        var step = System.Math.Min(speed * dt, dist);
        var inv = 1f / dist;
        // Y palliative (Fix 3): the server has NO terrain heightmap to sample, so instead of freezing Y at
        // the spawn/last-waypoint height (which leaves NPCs running on top of / under the target on slopes),
        // lerp Y toward the steer target's Y each tick — targetPos.Y is the player's grounded height while
        // pursuing (or the return anchor's height while homing). Reuses SoftNpcPathMotion.YBlendPerSecond
        // for consistency. Explicitly APPROXIMATE: it tracks the target's height, not real terrain, so it
        // still won't follow convex hills between the two — it only shrinks the Y gap (also helps Fix 2).
        var yAlpha = System.Math.Clamp(SoftNpcPathMotion.YBlendPerSecond * dt, 0f, 1f);
        var newY = entity.Position.Y + ((targetPos.Y - entity.Position.Y) * yAlpha);
        var newPos = new Vector3(
            entity.Position.X + (dx * inv * step),
            newY,
            entity.Position.Z + (dz * inv * step));
        var velocity = new Vector3(dx * inv * speed, 0f, dz * inv * speed);
        var rotation = YawQuaternion(dx, dz);

        switch (entity)
        {
            case Vehicle vehicle:
                vehicle.ApplyServerMove(newPos, rotation, velocity);
                break;
            case Creature creature:
                creature.ApplyServerMove(newPos, rotation, velocity, newPos);
                break;
        }
    }

    private static Quaternion YawQuaternion(float dx, float dz)
    {
        var yaw = (float)System.Math.Atan2(dx, dz);
        var half = yaw * 0.5f;
        return new Quaternion(0f, (float)System.Math.Sin(half), 0f, (float)System.Math.Cos(half));
    }

    private static bool AggroScanDue(ClonedObjectBase entity, NpcAiState npcAi, long nowMs)
    {
        return nowMs - npcAi.LastAggroScanMs >= ScanIntervalMs;
    }

    /// <summary>
    /// Records a completed scan, offsetting the stored timestamp by <c>coid % ScanIntervalMs</c> so
    /// NPCs that first tick on the same frame re-scan on staggered frames afterward.
    /// </summary>
    private static void StampScan(ClonedObjectBase entity, NpcAiState npcAi, long nowMs)
    {
        npcAi.LastAggroScanMs = nowMs - (entity.ObjectId.Coid % ScanIntervalMs);
    }

    /// <summary>
    /// Sets the combat state and dirties the wire state field: the vehicle StateMask (its byte lives
    /// on the driver creature) or the creature StateMask. See <see cref="HBAICombatState"/>.
    /// </summary>
    internal static void SetCombatState(ClonedObjectBase entity, HBAICombatState state)
    {
        var npcAi = GetNpcAi(entity);
        if (npcAi == null)
            return;

        npcAi.CombatState = state;

        switch (entity)
        {
            case Vehicle vehicle:
                vehicle.Ghost?.SetMaskBits(GhostVehicle.StateMask);
                if (vehicle.Owner?.GetAsCreature() is Creature driver)
                    driver.AiCombatState = (byte)state;
                break;
            case Creature creature:
                creature.Ghost?.SetMaskBits(GhostCreature.StateMask);
                creature.AiCombatState = (byte)state;
                break;
        }
    }

    private static NpcAiState GetNpcAi(ClonedObjectBase entity) => entity switch
    {
        Vehicle vehicle => vehicle.NpcAi,
        Creature creature => creature.NpcAi,
        _ => null,
    };
}
