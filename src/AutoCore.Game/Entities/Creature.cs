namespace AutoCore.Game.Entities;

using System.Linq;
using System.Text;
using AutoCore.Game.Constants;
using AutoCore.Game.Managers;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL.Ghost;

public class Creature : SimpleObject
{
    public int EnhancementId { get; private set; } = -1;

    /// <summary>Creature-enhancement (tCreatureEnhancement) results applied at spawn — see <see cref="ApplyEnhancement"/>.</summary>
    public bool IsElite { get; private set; }
    public byte TreasureRolls { get; private set; }
    public short AttributeCombatBonus { get; private set; }
    public short AttributePerceptionBonus { get; private set; }

    public Vector3 Velocity { get; private set; }
    public Vector3 AngularVelocity { get; private set; }
    public Vector3 TargetPosition { get; private set; }
    public long SpawnOwner { get; set; }
    public int SpawnSlot { get; set; } = -1;
    public byte Level { get; set; } = 1;

    // ===== SCAR NPC-AI/ghost seam placeholders (#14/#15) — inert unless EnableNpcAiEngine; easy to delete. =====
    /// <summary>Ghost AI state byte sent under the creature StateMask (see HBAICombatState); wire gated by EnableAiStateWire.</summary>
    public byte AiCombatState { get; set; }

    public long CoidCurrentPath { get; set; } = -1;
    public float PatrolDistance { get; set; }
    public bool PathReversing { get; set; }

    // ===== On-foot creature ATTACK fields (drives NpcCombatAi.TickCombat's creature fire branch). =====
    // Populated lazily on first combat via EnsureAttackProfile() from CreatureSpecific.Skills + the global
    // skill catalog; a caller/test may also set them directly (respected when no clonebase skill data
    // exists). Inert unless the master NpcEngineToggle is on (TryAttack short-circuits).

    /// <summary>World-unit distance at which this creature can land an attack. Melee ≈ 6, ranged ≈ 38.
    /// Must be &gt; 0 so the combat brain's inRange test isn't trivially true (see NpcCombatAi).</summary>
    public float AttackRange { get; set; }

    /// <summary>Pre-mitigation attack damage (the amount fed to DamageCalculator.ComputeFixed).</summary>
    public int AttackDamage { get; set; }

    /// <summary>Damage-type channel (0=physical .. 5), i.e. the skill damage ElementType low16 minus 0x11.</summary>
    public int AttackDamageType { get; set; }

    /// <summary>Cooldown between attacks (ms) = the combat SkillSet.PauseTime.</summary>
    public long AttackCooldownMs { get; set; }

    /// <summary>Combat SkillSet.SkillId (for the future 0x2031 attack-animation cast; -1 = none).</summary>
    public int AttackSkillId { get; set; } = -1;

    /// <summary>
    /// The creature's engagement/strike range, resolving the attack profile on first read so it is always
    /// &gt; 0 before the combat brain's inRange test (NpcCombatAi.EngagementRange). Reading it during
    /// Engage/Combat guarantees a melee mob is treated as melee (≈6) and a ranged mob as ranged (≈38) from
    /// the first tick, instead of a 0 range that makes inRange trivially true.
    /// </summary>
    public float EngagementAttackRange
    {
        get
        {
            EnsureAttackProfile();
            return AttackRange;
        }
    }

    // Default 0 (never-attacked): server nowMs is Environment.TickCount64 (large positive), so the first
    // cooldown check nowMs-0 always clears. Matches Vehicle's _lastFireMs* pattern. (Do NOT use long.MinValue
    // — nowMs - long.MinValue overflows and wraps negative, which would fail the first cooldown gate.)
    private long _lastAttackMs;
    private bool _attackProfileResolved;

    // Level-scaled fallback / default tuning (used when the creature has no authored combat skill or the
    // skill has no damage element). Kept intentionally modest so a mob is a threat, not a one-shot.
    private const float DefaultMeleeAttackRange = 6f;
    private const float DefaultRangedAttackRange = 38f;
    private const long DefaultAttackCooldownMs = 1500;
    private const int AttackBaseDamage = 8;
    private const int AttackDamagePerLevel = 2;
    private const int AttackDamageCap = 400;

    /// <summary>
    /// On-foot creature attack (NpcCombatAi.TickCombat's creature branch). Cooldown-gated on
    /// <see cref="AttackCooldownMs"/>; computes mitigated damage via the shared
    /// <see cref="Combat.DamageCalculator.ComputeFixed"/> (armor/resist, no hit-roll), applies it to the
    /// target (which also aggroes the target onto us via the 2-arg TakeDamage), and — the client-visible
    /// part — sends the SAME 0x2023 EMSG_Sector_Damage packet vehicle fire uses, but with this creature's
    /// LOCAL COID as the attacker (Global==false satisfies the client's local-attacker requirement), so
    /// floaters render and HP drops on the victim. Routes a lethal hit through the existing player-death
    /// path (SetMurderer + OnDeath), exactly as a vehicle NPC like Gunny does. Gated on the engine master.
    /// Returns true when an attack actually landed this tick.
    /// </summary>
    public bool TryAttack(ClonedObjectBase target, long nowMs)
    {
        if (!Npc.NpcEngineToggle.Enabled)
            return false;
        if (target == null || target.IsCorpse || IsCorpse || target.IsInvincible)
            return false;

        EnsureAttackProfile();

        // Cooldown gate on PauseTime (no double-hit within the cooldown window).
        if (AttackCooldownMs > 0 && nowMs - _lastAttackMs < AttackCooldownMs)
            return false;
        _lastAttackMs = nowMs;

        // Deterministic per-tick RNG seeded from the server tick + coid (same pattern as vehicle fire).
        var rng = new System.Random(unchecked((int)(nowMs ^ ObjectId.Coid)));
        var dmg = Combat.DamageCalculator.ComputeFixed(target, AttackDamage, AttackDamageType, rng, 0);
        var dealt = target.TakeDamage(dmg, this);
        if (dealt <= 0)
            return false;

        // Client-visible damage: the victim connection is the required recipient (an on-foot creature has
        // no attacker connection of its own). Reuses the unchanged 0x2023 bytes — only the attacker COID is
        // a creature and the recipient is the victim (comb-r6 witness-send parity, victim-conn subset).
        var conn = target.GetSuperCharacter(false)?.OwningConnection;
        if (conn != null)
        {
            var packet = new Packets.Sector.DamagePacket
            {
                Attacker = ObjectId,
                Target = target.ObjectId,
                Damage = (short)System.Math.Clamp(dealt, 1, (int)short.MaxValue),
                Primary = true,
                IsCrit = false,
            };
            try { conn.SendGamePacket(packet, skipOpcode: true); }
            catch { /* never let a send fault break the AI tick */ }
        }

        // Lethal hit → route through the SAME player-death path a vehicle NPC uses (SetMurderer + OnDeath);
        // the client drives its own death FX + INC respawn-airlift request (RespawnManager). Murderer=this
        // creature so death attribution/loot resolve against it. Guarded so a stray double-call can't NRE.
        if (target.GetCurrentHP() <= 0 && !target.IsCorpse)
        {
            target.SetMurderer(this);
            target.OnDeath(DeathType.Silent);
        }

        return true;
    }

    /// <summary>
    /// Populates the attack fields on first combat. Prefers the creature's authored combat skill
    /// (CreatureSpecific.Skills keyed by the combat AI-state byte = HBAICombatState.Combat), reading the
    /// cooldown (PauseTime), melee-vs-ranged range (StopsToAttack), skill id, and authentic damage from the
    /// global skill catalog. Falls back to a level-scaled melee default when there is no clonebase skill
    /// data, no combat skill, or the skill has no damage element. Idempotent.
    /// </summary>
    private void EnsureAttackProfile()
    {
        if (_attackProfileResolved)
            return;
        _attackProfileResolved = true;

        var spec = (CloneBaseObject as CloneBases.CloneBaseCreature)?.CreatureSpecific;
        var combatSet = spec != null ? SelectCombatSkillSet(spec) : null;

        if (combatSet is SkillSet s)
        {
            AttackSkillId = s.SkillId;
            AttackCooldownMs = s.PauseTime > 0 ? s.PauseTime : DefaultAttackCooldownMs;
            // StopsToAttack marks a melee skill (closes to contact); otherwise treat as ranged.
            AttackRange = s.StopsToAttack ? DefaultMeleeAttackRange : DefaultRangedAttackRange;

            var authored = ResolveSkillDamage(s.SkillId, s.SkillLevel, out var type);
            if (authored > 0)
            {
                AttackDamage = authored;
                AttackDamageType = type;
            }
        }

        // Fill any still-unset field with a level-scaled melee default. Pre-set values (>0) are respected,
        // which is also how a test can inject explicit range/damage/cooldown for a clonebase-less creature.
        if (AttackRange <= 0f)
            AttackRange = DefaultMeleeAttackRange;
        if (AttackCooldownMs <= 0)
            AttackCooldownMs = DefaultAttackCooldownMs;
        if (AttackDamage <= 0)
        {
            AttackDamage = LevelScaledAttackDamage();
            AttackDamageType = 0;
        }

        // Safety rail: never let a data surprise (a mis-scaled authored skill value) turn a mob into a
        // one-shot. This is a pre-mitigation cap; live-tune AttackDamageCap if real content needs headroom.
        AttackDamage = System.Math.Clamp(AttackDamage, 1, AttackDamageCap);
    }

    /// <summary>
    /// Picks the creature's combat SkillSet: prefer the combat AI-state list
    /// (<see cref="Constants.HBAICombatState.Combat"/> = 2), else any non-empty list; within it take the
    /// highest-<see cref="SkillSet.Weight"/> entry (retail's selection bias). Returns null when there are none.
    /// </summary>
    private static SkillSet? SelectCombatSkillSet(CloneBases.Specifics.CreatureSpecific spec)
    {
        if (spec.Skills == null || spec.Skills.Count == 0)
            return null;

        System.Collections.Generic.List<SkillSet> list = null;
        if (spec.Skills.TryGetValue((byte)Constants.HBAICombatState.Combat, out var combat) && combat is { Count: > 0 })
            list = combat;
        else
            foreach (var kv in spec.Skills)
                if (kv.Value is { Count: > 0 }) { list = kv.Value; break; }

        if (list == null || list.Count == 0)
            return null;

        var best = list[0];
        foreach (var ss in list)
            if (ss.Weight > best.Weight)
                best = ss;
        return best;
    }

    /// <summary>
    /// Authentic per-skill attack damage from the global skill catalog. Damage elements are the skill
    /// Elements whose ElementType low-16 is 0x11..0x16 — the six enumDamageType channels (0x11=physical
    /// /type0 .. 0x16=type5), per client CVOGSkillModifiers::decodeSkillElements @0x5495f0 →
    /// decodeDamageFlags @0x549320. Magnitude = ValueBase + ValuePerLevel*SkillLevel; the largest channel
    /// is taken as the creature's primary attack (mirrors DamageCalculator's primary-type pick). Returns 0
    /// (→ level-scaled fallback) when skills aren't loaded / the skill has no damage element.
    /// </summary>
    private static int ResolveSkillDamage(int skillId, int skillLevel, out int damageType)
    {
        damageType = 0;
        var skills = AssetManager.Instance?.GetAllSkills();
        if (skills == null || !skills.TryGetValue(skillId, out var skill) || skill?.Elements == null)
            return 0;

        var bestMag = 0f;
        foreach (var e in skill.Elements)
        {
            var low = e.ElementType & 0xffff;
            if (low < 0x11 || low > 0x16)
                continue;
            var mag = e.ValueBase + e.ValuePerLevel * skillLevel;
            if (mag > bestMag)
            {
                bestMag = mag;
                damageType = low - 0x11;
            }
        }

        return bestMag > 0f ? (int)System.MathF.Round(bestMag) : 0;
    }

    /// <summary>Level-scaled fallback attack damage (analogous to <see cref="ScaleHealthForLevel"/>): a mob
    /// is a threat but not a one-shot. TODO: authentic skill-element damage (see <see cref="ResolveSkillDamage"/>)
    /// is preferred; this only fires when the creature has no combat skill / damage element / loaded catalog.</summary>
    private int LevelScaledAttackDamage()
        => System.Math.Clamp(AttackBaseDamage + (Level - 1) * AttackDamagePerLevel, AttackBaseDamage, AttackDamageCap);
    // ===== end on-foot creature ATTACK fields =====

    /// <summary>
    /// Server-side AI runtime state; must remain null for player-controlled <see cref="Character"/>
    /// instances — assign only when `this is not Character`.
    /// </summary>
    public Npc.NpcAiState NpcAi
    {
        get => _npcAi;
        set
        {
            if (value != null && this is Character)
                throw new System.InvalidOperationException("NpcAi must remain null for player-controlled Character instances.");

            _npcAi = value;
        }
    }
    private Npc.NpcAiState _npcAi;

    /// <summary>
    /// Whether interacting with this NPC can open the mission dialog. Wired to our real mission-giver
    /// determination (any authored mission whose giver NPC CBID matches this creature); cached on first
    /// read and settable for tests. Only read on the interest/ghost-priority paths (engine-on).
    /// </summary>
    private bool? _isMissionGiver;
    public bool IsMissionGiver
    {
        get => _isMissionGiver ??=
            AssetManager.Instance != null
            && AssetManager.Instance.GetAllMissions().Any(m => m.NPC == CBID);
        set => _isMissionGiver = value;
    }

    /// <summary>
    /// Applies a server-authoritative pose/velocity/target update (NPC movement tick) and marks the
    /// ghost's PositionMask dirty. Safe to call before the ghost exists.
    /// </summary>
    public void ApplyServerMove(Vector3 position, Quaternion rotation, Vector3 velocity, Vector3 targetPosition)
    {
        Position = position;
        Rotation = rotation;
        Velocity = velocity;
        TargetPosition = targetPosition;

        Ghost?.SetMaskBits(GhostObject.PositionMask);
    }
    // ===== end SCAR seam =====

    public Creature()
        : base(GraphicsObjectType.GraphicsPhysics)
    {
    }

    public override Creature GetAsCreature() => this;
    public override Creature GetSuperCreature() => this;

    public virtual byte GetLevel() => Level;

    public void ScaleHealthForLevel(byte baseLevel)
    {
        // This is FAR from perfect or accurate, but it's based off extremely limited information that I have. - Floppy
        // Scale health based on level - linear scaling from level 1
        // BaseHP is the HP at level 1 (e.g., 37 HP for level 1 biomeck instructors)
        // Formula: BaseHP + (Level - 1) * HPPerLevel
        // Level 1: BaseHP (e.g., 37)
        // Level 6-8: ~79 HP, so HPPerLevel = (79 - 37) / (6-1) ≈ 8.4, use 8
        var baseHP = CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;
        var levelDiff = Level - 1; // Scale from level 1, not BaseLevel
        const int hpPerLevel = 8; // HP increase per level above level 1
        var scaledHP = baseHP + (levelDiff * hpPerLevel);
        HP = MaxHP = Math.Max(1, scaledHP);
    }

    /// <summary>
    /// Apply a selected creature enhancement (a tCreatureEnhancement tier row) to this creature — the
    /// AutoCore port of CVOGCreatureGenerator::ApplyEnhancement @0x568250. Sets the enhanced level
    /// (elite = base-100+adjust, normal = base+adjust), scales HP by rlHPPercentage on top of the base
    /// level-scaling, and records the attribute / treasure / elite mods for combat, loot and the ghost wire.
    /// </summary>
    public void ApplyEnhancement(EntityTemplates.CreatureEnhancement enhancement, int baseLevel)
    {
        IsElite = enhancement.IsElite; // sinLevelAdjust > 99
        var lvl = IsElite
            ? baseLevel - 100 + enhancement.LevelAdjust
            : baseLevel + enhancement.LevelAdjust;
        Level = (byte)Math.Max(1, Math.Min(255, lvl));

        // Base level-scaling first (uses the just-set enhanced Level), then the enhancement HP multiplier.
        ScaleHealthForLevel((byte)baseLevel);
        MaxHP = HP = Math.Max(1, (int)Math.Round(MaxHP * (double)enhancement.HPPercentage));

        AttributeCombatBonus = enhancement.CombatAdjust;
        AttributePerceptionBonus = enhancement.PerceptionAdjust;
        TreasureRolls = enhancement.TreasureRolls;
        EnhancementId = enhancement.Id;
    }

    public override void WriteToPacket(CreateSimpleObjectPacket packet)
    {
        base.WriteToPacket(packet);

        if (packet is CreateCharacterPacket)
            return;

        // SCAR seam (#14/#15): feed the extended CreateCreature fields from our real spawn values.
        // Only emitted on the wire when EnableCreateCreatureExtended is on (gated inside the packet).
        if (packet is CreateCreaturePacket creaturePacket)
        {
            creaturePacket.EnhancementId = EnhancementId;
            creaturePacket.Level = Level;
            creaturePacket.IsElite = IsElite;
            creaturePacket.DoesntCountAsSummon = false;
            // CoidCurrentVehicle is set by the caller (foreign vehicle scope) when linking to a chassis.
        }
    }

    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostCreature();
        Ghost.SetParent(this);
    }

    public override void OnDeath(DeathType deathType)
    {
        base.OnDeath(deathType);

        // Save object ID and map reference before removal
        var creatureObjectId = ObjectId;
        var map = Map;

        // Try to find the killer character early (for loot and chat notification)
        Character killerCharacter = null;
        if (Murderer.Coid > 0)
        {
            var murdererObj = ObjectManager.Instance.GetObject(Murderer);
            killerCharacter = murdererObj?.GetSuperCharacter(false);
        }

        // Notify the owning spawn point so it drops this corpse and schedules a RespawnTime-driven refill.
        if (map != null && SpawnOwner > 0 && map.GetObjectByCoid(SpawnOwner) is SpawnPoint spawnPoint)
            spawnPoint.OnCreatureDied(this);

        // Generate loot for this creature
        if (map != null)
        {
            var lootItems = LootManager.Instance.GenerateLoot(this);
            
            if (lootItems.Count > 0)
            {
                var random = new System.Random();
                foreach (var cbid in lootItems)
                {
                    // Equipment items (armor, weapons, etc.) require auto-loot since the client
                    // doesn't allow picking them up from the ground
                    if (LootManager.Instance.RequiresAutoLoot(cbid))
                    {
                        if (killerCharacter != null)
                        {
                            LootManager.Instance.AutoLootItem(cbid, killerCharacter);
                        }
                        else
                        {
                            // No killer found - spawn on ground anyway (won't be pickable but visible)
                            SpawnLootOnGround(cbid, random);
                        }
                    }
                    else
                    {
                        // Regular items (consumables, resources) can be picked up from ground
                        SpawnLootOnGround(cbid, random);
                    }
                }
            }

            // Remove creature from map (SetMap(null) handles calling LeaveMap internally)
            SetMap(null);

            // Broadcast destroy packet to all players in the map so they remove the creature client-side
            var destroyPacket = new DestroyObjectPacket(creatureObjectId);
            foreach (var character in map.Objects.Values.OfType<Character>().Where(c => c.OwningConnection != null))
            {
                character.OwningConnection.SendGamePacket(destroyPacket);
            }

            // Notify killer that death animation packet is missing
            if (killerCharacter?.OwningConnection != null)
            {
                try
                {
                    var message = "Death animation packet is missing for creature death";
                    var msgLen = (short)(Encoding.UTF8.GetByteCount(message) + 1); // include null terminator
                    killerCharacter.OwningConnection.SendGamePacket(new BroadcastPacket
                    {
                        ChatType = ChatType.SystemMessage,
                        SenderCoid = (ulong)creatureObjectId.Coid,
                        IsGM = false,
                        Sender = "System",
                        MessageLength = msgLen,
                        Message = message
                    });
                }
                catch
                {
                    // Never let chat break death handling
                }
            }
        }
    }

    private void SpawnLootOnGround(int cbid, System.Random random)
    {
        // Calculate random offset: random angle, 1-2 units distance
        var angle = (float)(random.NextDouble() * 2.0 * System.Math.PI);
        var distance = 1.0f + (float)(random.NextDouble() * 1.0); // 1-2 units
        var offsetX = (float)(System.Math.Cos(angle) * distance);
        var offsetZ = (float)(System.Math.Sin(angle) * distance);
        
        var lootPosition = new Vector3(
            Position.X + offsetX,
            Position.Y,
            Position.Z + offsetZ
        );
        
        LootManager.Instance.SpawnLootItem(cbid, lootPosition, Rotation, Map);
    }

    public void HandleMovement(CreatureMovedPacket packet)
    {
        if (Ghost == null)
            return;

        if (packet.ObjectId != ObjectId)
            throw new Exception("WTF? Someone else moves me?");

        // Update position
        Position = packet.Location;
        Rotation = packet.Rotation;
        Velocity = packet.Velocity;
        AngularVelocity = packet.AngularVelocity;
        TargetPosition = packet.TargetPosition;

        Ghost.SetMaskBits(GhostObject.PositionMask);

        // Update target
        if (Target != null)
        {
            if (packet.Target.Coid == -1)
            {
                Target = null;

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
            else if (packet.Target != Target.ObjectId)
            {
                Target = ObjectManager.Instance.GetObject(packet.Target);

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
        }
        else if (packet.Target.Coid != -1)
        {
            Target = ObjectManager.Instance.GetObject(packet.Target);

            Ghost.SetMaskBits(GhostObject.TargetMask);
        }
    }
}
