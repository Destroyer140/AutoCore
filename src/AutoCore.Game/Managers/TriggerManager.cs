namespace AutoCore.Game.Managers;

using AutoCore.Game.Entities;
using AutoCore.Game.Structures;
using AutoCore.Utils;
using AutoCore.Utils.Memory;
using System.Collections.Concurrent;
using System.Linq;

public class TriggerManager : Singleton<TriggerManager>
{
    // Track which triggers have already fired for each object to prevent repeated triggering
    // Key: (ObjectCoid, TriggerCoid), Value: true if currently inside trigger zone and already triggered
    private readonly ConcurrentDictionary<(long ObjectCoid, long TriggerCoid), bool> _activeTriggers = new();

    // One-shot dedup for condition-driven ("remote") logic-trigger fires. Key: (CharacterCoid, TriggerCoid).
    private readonly ConcurrentDictionary<(long, long), bool> _firedConditionalTriggers = new();

    // TriggerTemplate.ActivateDelay is parsed from map data but was never honored anywhere: every
    // trigger fire (collision, remote/conditional, or Activate-cascade) ran its reaction list
    // INSTANTLY. Ground-truthed on the Red Tape airlock big-door sequence (map 707): trigger 17903
    // "l1_rem_airlockstationary" has ActivateDelay=18 (an 18-SECOND real-time dwell meant to let the
    // door's open animation play out) but fired var[218]=1 in the same tick it was cascaded, which
    // instantly satisfied the close-sequence's remote trigger (17933, condition var[218]==1) and
    // hid/re-closed the door within ~2ms of it starting to open -> looks exactly like "the gate opens
    // then reverses partway through". This Timer defers the reaction fire by ActivateDelay seconds.
    private readonly AutoCore.Utils.Timer.Timer _delayTimer = new();
    private long _delayedFireSeq;

    public void Update(long delta) => _delayTimer.Update(delta);

    /// <summary>
    /// Fires a trigger's reaction list, honoring <see cref="TriggerTemplate.ActivationCount"/> (caps
    /// how many times this trigger instance may ever fire; -1 = unlimited) and
    /// <see cref="TriggerTemplate.ActivateDelay"/> (defers the fire by N seconds instead of running it
    /// instantly). This is the single entry point all trigger-fire paths (physical collision, remote
    /// conditional re-evaluation, and Activate-reaction cascades) should use instead of calling
    /// SectorMap.TriggerReactions directly with a raw reaction list.
    /// </summary>
    public void FireTriggerReactions(ClonedObjectBase activator, Trigger trigger)
    {
        if (trigger.Template.ActivationCount == 0)
            return;

        if (trigger.Template.ActivationCount > 0 && trigger.FireCount >= trigger.Template.ActivationCount)
            return;

        trigger.FireCount++;

        var map = activator?.Map;
        if (map == null)
            return;

        if (trigger.Template.ActivateDelay > 0f)
        {
            var name = $"triggerfire_{System.Threading.Interlocked.Increment(ref _delayedFireSeq)}";
            _delayTimer.Add(name, (long)(trigger.Template.ActivateDelay * 1000), false, () =>
            {
                // Activator may have left the map (disconnect, zone transfer) while this was pending.
                if (activator.Map != map)
                    return;

                // Re-evaluate the trigger's conditions at FIRE time (after the delay): a conditional trigger
                // must honor its conditions no matter how it was reached — the collision and variable-change
                // paths already do this, but the Activate-cascade path did not. Without this, a self-
                // re-activating conditional PULSE loops forever: e.g. the tutorial "nagline" (trigger 16234,
                // cond var[46]=="has completed 554" EqualTo var[50]==0) fires the "watch the arrow" toast +
                // re-activates itself every 8s, and never stops even once New Day Dawning is completed.
                if (trigger.Template.DoConditionals && !trigger.ConditionsPass(activator))
                    return;

                map.TriggerReactions(activator, trigger.Template.Reactions);
            });
            return;
        }

        if (trigger.Template.DoConditionals && !trigger.ConditionsPass(activator))
            return;

        map.TriggerReactions(activator, trigger.Template.Reactions);
    }

    /// <summary>
    /// RE-verified (2026-07-06): every dying CVOGEntity (client CVOGEntity_EnterDeathState @0x519d80 -
    /// universal for Creature/Vehicle/GraphicsObject, also reached from CVOGGraphicsObject_ApplyDamageDelta)
    /// reads a per-PLACED-INSTANCE 3-slot "TriggerEvents" field (ObjectTemplate.TriggerEvents - already
    /// parsed by AutoCore's map loader but never used anywhere) and dispatches slot 0 as an "on-death
    /// trigger": FUN_004d2700 looks the coid up via CVOGEntityList, __RTDynamicCasts it to CVOGTrigger,
    /// and FUN_004d0250 queues it to fire (same effect as our own FireTriggerReactions). -1 = no linked
    /// trigger (verified: the sentinel is checked as `(coidLow & coidHigh) != 0xffffffff`).
    /// Ground-truthed on the Red Tape/Quick Thinking condenser (map 707, coid 9301): TriggerEvents =
    /// [14128, -1, -1], where 14128 = "L1_rem_destroystationaryFX_actuator" - the trigger that deletes
    /// the condenser's smoke/spark FX props (l1_delete_extracondenser_fx). Our kill-credit path
    /// (NpcInteractHandler.TryCreditKillObjectiveTarget) destroys the object directly without touching
    /// the reaction graph at all, so this per-object on-death trigger was never firing, orphaning the FX
    /// permanently. This is a GENERIC engine fix (any placed object with a non-(-1) TriggerEvents[0]
    /// benefits), not condenser-specific - called from ClonedObjectBase.OnDeath, the existing universal
    /// per-entity death hook.
    /// </summary>
    public void FireOnDeathTrigger(ClonedObjectBase deadObject)
    {
        var map = deadObject?.Map;
        if (map == null)
            return;

        if (!map.MapData.Templates.TryGetValue(deadObject.ObjectId.Coid, out var template)
            || template.TriggerEvents == null || template.TriggerEvents.Length == 0)
        {
            return;
        }

        var triggerCoid = template.TriggerEvents[0];
        if (triggerCoid < 0)
            return;

        if (map.Triggers.TryGetValue(new TFID(triggerCoid, false), out var trigger))
        {
            Logger.WriteLog(LogType.Debug,
                "OnDeath trigger: {0} coid={1} dispatching linked trigger {2}",
                deadObject.GetType().Name, deadObject.ObjectId.Coid, triggerCoid);
            FireTriggerReactions(deadObject, trigger);
        }
    }

    /// <summary>
    /// Called when a logic variable changes (e.g. a VariableSet reaction). Re-evaluates small-radius
    /// "remote" logic triggers that reference that variable in a condition, and fires (once) any whose
    /// conditions now pass — faithful to the client's variable-watcher notification. Large collision
    /// triggers still require physical entry and are not fired here.
    /// </summary>
    public void OnVariableChanged(ClonedObjectBase activator, int varId)
    {
        var map = activator?.Map;
        if (map == null)
            return;

        var actorCoid = (activator.GetAsCharacter() ?? activator.GetSuperCharacter(false))?.ObjectId.Coid
            ?? activator.ObjectId.Coid;

        foreach (var kvp in map.Triggers)
        {
            var trigger = kvp.Value;
            if (trigger.Template.Conditions.Count == 0 || trigger.Scale > 2.0f)
                continue;

            if (!trigger.Template.Conditions.Any(c => c.LeftId == varId || c.RightId == varId))
                continue;

            var key = (actorCoid, kvp.Key.Coid);
            if (_firedConditionalTriggers.ContainsKey(key))
                continue;

            if (trigger.ConditionsPass(activator))
            {
                _firedConditionalTriggers[key] = true;
                FireTriggerReactions(activator, trigger);
            }
        }
    }

    public void CheckTriggersFor(ClonedObjectBase clonedObject)
    {
        if (clonedObject is null)
            return;

        var map = clonedObject.Map;
        if (map is null)
            return;

        var objectCoid = clonedObject.ObjectId.Coid;

        foreach (var triggerKvp in map.Triggers)
        {
            var trigger = triggerKvp.Value;
            var triggerCoid = trigger.ObjectId.Coid;
            var key = (objectCoid, triggerCoid);

            // Check if the object can trigger this trigger (is within range and meets conditions)
            var canTrigger = trigger.CanTrigger(clonedObject);
            var alreadyTriggered = _activeTriggers.TryGetValue(key, out var isActive) && isActive;

            if (canTrigger)
            {
                if (!alreadyTriggered)
                {
                    // Object just entered the trigger zone - fire the reactions
                    _activeTriggers[key] = true;
                    FireTriggerReactions(clonedObject, trigger);
                }
                // If already triggered, don't fire again (player is still in the zone)
            }
            else
            {
                if (alreadyTriggered)
                {
                    // Object left the trigger zone - reset the triggered state
                    _activeTriggers.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>
    /// Clear all trigger states for an object (e.g., when they leave the map)
    /// </summary>
    public void ClearTriggersFor(long objectCoid)
    {
        var keysToRemove = _activeTriggers.Keys.Where(k => k.ObjectCoid == objectCoid).ToList();
        foreach (var key in keysToRemove)
        {
            _activeTriggers.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Clear trigger states for a specific trigger (e.g., when it's reset)
    /// </summary>
    public void ClearTrigger(long triggerCoid)
    {
        var keysToRemove = _activeTriggers.Keys.Where(k => k.TriggerCoid == triggerCoid).ToList();
        foreach (var key in keysToRemove)
        {
            _activeTriggers.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Reset a specific trigger for a specific object (e.g., from a ResetTrigger reaction)
    /// </summary>
    public void ResetTriggerFor(long objectCoid, long triggerCoid)
    {
        _activeTriggers.TryRemove((objectCoid, triggerCoid), out _);
    }
}
