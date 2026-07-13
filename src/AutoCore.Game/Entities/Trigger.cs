namespace AutoCore.Game.Entities;

using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Structures;
using System.Diagnostics;

public enum TriggerTargetType
{
    Players = 0,
    Creatures = 1,
    Vehicles = 2,
    MapEnemies = 3,
    List = 4,
    SummonTemplate = 5,
    SummonCBID = 6
}

public class Trigger : GraphicsObject
{
    public TriggerTemplate Template { get; set; }
    public long LeftObject { get; set; }
    public long RightObject { get; set; }

    /// <summary>
    /// How many times this trigger instance has fired its reaction list. Compared against
    /// <see cref="TriggerTemplate.ActivationCount"/> (-1 = unlimited) by <see cref="Managers.TriggerManager"/>.
    /// </summary>
    public int FireCount { get; set; }

    public Trigger(TriggerTemplate template)
        : base(GraphicsObjectType.GraphicsPhysics)
    {
        Template = template;
    }

    public bool CanTrigger(ClonedObjectBase activator)
    {
        if (activator is null || activator.Map is null)
            return false;

        if (activator is Character && Template.TargetType != TriggerTargetType.Players)
            return false;

        if (activator is Vehicle vehicle)
        {
            if (vehicle.GetSuperCharacter(false) != null)
            {
                if (Template.TargetType != TriggerTargetType.Players
                    && Template.TargetType != TriggerTargetType.Vehicles)
                {
                    return false;
                }
            }
            else if (Template.TargetType != TriggerTargetType.Vehicles)
            {
                return false;
            }
        }

        if (activator is Creature && Template.TargetType != TriggerTargetType.Creatures)
            return false;

        if (activator.Position.DistSq(Position) > Scale * Scale)
            return false;

        // Same any-of / all-of evaluation as ConditionsPass (which correctly rejects an any-of trigger
        // when none of its conditions are satisfied — the old inline loop fell through to true here).
        if (!ConditionsPass(activator))
            return false;

        return true;
    }

    public bool TriggerIfPossible(ClonedObjectBase clonedObject)
    {
        if (!CanTrigger(clonedObject))
            return false;

        clonedObject.Map.TriggerReactions(clonedObject, Template.Reactions);

        return true;
    }

    /// <summary>
    /// Evaluates only this trigger's conditions (no target-type / distance check). Used for "remote"
    /// logic triggers that fire when a watched logic variable changes rather than on player collision.
    /// </summary>
    public bool ConditionsPass(ClonedObjectBase activator)
    {
        if (Template.Conditions.Count == 0)
            return true;

        foreach (var condition in Template.Conditions)
        {
            var conditionSatisfied = condition.Check(activator);
            if (conditionSatisfied && !Template.AllConditionsNeeded)
                return true;

            if (!conditionSatisfied && Template.AllConditionsNeeded)
                return false;
        }

        // Reached the end with no early-out. AllConditionsNeeded: every condition passed -> true.
        // Any-of (AllConditionsNeeded=false): none were satisfied above -> false.
        return Template.AllConditionsNeeded;
    }
}

public enum ConditionalType
{
    LessThan = 0,
    GreaterThan = 1,
    LessThanOrEqualTo = 2,
    GreaterThanOrEqualTo = 3,
    EqualTo = 4,
    NotEqualTo = 5
}

public enum ConditionalObjectSourceType
{
    Object = 0,
    Activator = 1
}

public class TriggerConditional
{
    public int LeftId { get; set; }
    public int RightId { get; set; }
    public ConditionalType Type { get; set; }

    public static TriggerConditional Read(BinaryReader reader)
    {
        var result = new TriggerConditional
        {
            LeftId = reader.ReadInt32(),
            RightId = reader.ReadInt32(),
            Type = (ConditionalType)reader.ReadByte()
        };

        reader.BaseStream.Position += 3;

        return result;
    }

    public bool Check(ClonedObjectBase activator)
    {
        // A condition compares two logic variables: var[LeftId] OP var[RightId] (both are variable
        // ids — GhidraMCP-verified against the client condition evaluator FUN_00579160). Values come
        // from the activating character's runtime logic-variable store.
        var character = activator?.GetAsCharacter() ?? activator?.GetSuperCharacter(false);
        var store = character?.EnsureLogicVariables();
        if (store == null)
            return false;

        var leftValue = store.Get(LeftId);
        var rightValue = store.Get(RightId);

        return Type switch
        {
            ConditionalType.LessThan => leftValue < rightValue,
            ConditionalType.GreaterThan => leftValue > rightValue,
            ConditionalType.LessThanOrEqualTo => leftValue <= rightValue,
            ConditionalType.GreaterThanOrEqualTo => leftValue >= rightValue,
            ConditionalType.EqualTo => leftValue == rightValue,
            ConditionalType.NotEqualTo => leftValue != rightValue,
            _ => false,
        };
    }
}
