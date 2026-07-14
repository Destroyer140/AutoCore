using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Game.Tests.Npc;

using AutoCore.Game.Entities;
using AutoCore.Game.Npc;
using AutoCore.Game.Structures;

/// <summary>
/// On-foot creature attacks (NpcCombatAi creature fire branch + Creature.TryAttack). Covers the two
/// must-haves: a creature at attack range deals mitigated damage to its target and honors the PauseTime
/// cooldown (no double-hit within the window), and the attack-range standoff lets a melee creature close
/// well inside the 14u vehicle anti-ram floor while a vehicle still holds at 14u.
/// </summary>
[TestClass]
public class CreatureAttackTests
{
    [TestInitialize]
    public void Setup() => NpcEngineToggle.Enabled = true;

    /// <summary>Bare creature (no clonebase) with explicit attack params — EnsureAttackProfile respects
    /// pre-set (&gt;0) fields, so the fallback path is exercised without loading game data.</summary>
    private static Creature MakeAttacker(long coid, int damage = 20, float range = 6f, long cooldownMs = 1000)
    {
        var c = new Creature();
        c.SetCoid(coid, false); // LOCAL sector object (Global==false) — client local-attacker requirement
        c.AttackDamage = damage;
        c.AttackRange = range;
        c.AttackCooldownMs = cooldownMs;
        c.AttackDamageType = 0; // physical, no resistance on a bare target -> deterministic dealt == damage
        return c;
    }

    private static Creature MakeTarget(long coid)
    {
        var t = new Creature();
        t.SetCoid(coid, false); // no owning connection -> TryAttack simply skips the packet send (no NRE)
        return t; // SimpleObject ctor seeds HP = MaxHP = 500
    }

    [TestMethod]
    public void TryAttack_AtRange_DealsDamageToTarget()
    {
        var attacker = MakeAttacker(5001);
        var target = MakeTarget(5002);
        var startHp = target.GetCurrentHP();

        var landed = attacker.TryAttack(target, nowMs: 10_000);

        Assert.IsTrue(landed, "Attack should land.");
        Assert.AreEqual(startHp - 20, target.GetCurrentHP(), "Target should lose exactly the (unmitigated) attack damage.");
    }

    [TestMethod]
    public void TryAttack_RespectsPauseTimeCooldown_NoDoubleHitWithinCooldown()
    {
        var attacker = MakeAttacker(5011, damage: 20, cooldownMs: 1000);
        var target = MakeTarget(5012);
        var startHp = target.GetCurrentHP();

        // First hit lands.
        Assert.IsTrue(attacker.TryAttack(target, nowMs: 10_000));
        Assert.AreEqual(startHp - 20, target.GetCurrentHP());

        // Second call within the cooldown window is refused — no double-hit.
        Assert.IsFalse(attacker.TryAttack(target, nowMs: 10_500), "Within PauseTime -> no attack.");
        Assert.AreEqual(startHp - 20, target.GetCurrentHP(), "HP unchanged inside cooldown.");

        // Once the cooldown elapses, it hits again.
        Assert.IsTrue(attacker.TryAttack(target, nowMs: 11_000), "PauseTime elapsed -> attack.");
        Assert.AreEqual(startHp - 40, target.GetCurrentHP());
    }

    [TestMethod]
    public void TryAttack_WhenEngineDisabled_DoesNothing()
    {
        NpcEngineToggle.Enabled = false;
        try
        {
            var attacker = MakeAttacker(5021);
            var target = MakeTarget(5022);
            var startHp = target.GetCurrentHP();

            Assert.IsFalse(attacker.TryAttack(target, nowMs: 10_000), "Bailed with the engine master.");
            Assert.AreEqual(startHp, target.GetCurrentHP());
        }
        finally
        {
            NpcEngineToggle.Enabled = true;
        }
    }

    [TestMethod]
    public void StandoffDistance_MeleeCreature_ClosesInsideVehicleFloor()
    {
        var melee = new Creature();
        melee.AttackRange = 6f;

        var range = NpcCombatAi.EngagementRange(melee, weapon: null);
        Assert.AreEqual(6f, range, 1e-4f, "A creature engages at its own AttackRange, not a weapon range.");

        var standoff = NpcCombatAi.StandoffDistance(melee, range);
        Assert.IsTrue(standoff < 14f, $"Melee creature must close inside the 14u vehicle floor (was {standoff}).");
        Assert.AreEqual(5f, standoff, 1e-4f, "max(6*0.8, MeleeContactFloor 5) == 5.");
    }

    [TestMethod]
    public void StandoffDistance_Vehicle_StillFloorsAt14()
    {
        // A short/unknown-range vehicle still parks at the 14u anti-ram floor (no regression).
        var vehicle = new Vehicle();
        var standoff = NpcCombatAi.StandoffDistance(vehicle, range: 0f);
        Assert.AreEqual(14f, standoff, 1e-4f);
    }
}
