namespace AutoCore.Game.Structures;

using System.Linq;
using AutoCore.Game.Managers;

/// <summary>
/// Represents a player's current quest/mission state.
/// The client expects 72 bytes per quest in CreateCharacterExtendedPacket.
///
/// Structure (72 bytes total), verified against the client parser CVOGCharacter::DecodePacket
/// @0x534bd0 (Ghidra) and matched to floppypancakes4u's fork:
/// - +0x00 mission id (int); +0x04 reserved
/// - +0x08 ten mission saved-state dwords (client copies into the mission's 0x30-byte extra-info,
///         inited to -1 for a newly granted mission)
/// - +0x30 GLOBAL active-objective id (int) — the client looks the objective up by THIS and inserts
///         it into the active-objective hash (+0x548); a wrong value here leaves the mission in the
///         journal hash (+0x540) with NO objective, so the journal UI never renders it ("mission
///         vanishes on map transfer" root cause).
/// - +0x34 four objective saved-state floats (RestoreRequirements progress slots); +0x44 reserved
/// </summary>
public class CharacterQuest
{
    public const int StructureSize = 72;
    public const int MaxObjectives = 8;

    public int MissionId { get; set; }
    public byte ActiveObjectiveSequence { get; set; }
    public byte State { get; set; } // 0 = active, 1 = completed, etc.

    // Progress for each objective (up to 8)
    // Each objective: 4 bytes current progress, 4 bytes max progress
    public int[] ObjectiveProgress { get; set; } = new int[MaxObjectives];
    public int[] ObjectiveMax { get; set; } = new int[MaxObjectives];

    /// <summary>v306: coids of the mission/quest items granted for this quest via a Deliver requirement's
    /// GiveItemOnStart (e.g. the GPS Unit CBID 20045). Runtime-only — NOT serialized in <see cref="Write"/>
    /// (the 72-byte wire record has no room). Used to DestroyObject the item on TakeItemAtEnd + re-grant on
    /// map entry.</summary>
    public List<long> GrantedItemCoids { get; } = new();

    public CharacterQuest(int missionId, byte activeObjectiveSequence = 0)
    {
        MissionId = missionId;
        ActiveObjectiveSequence = activeObjectiveSequence;
        State = 0; // Active

        // Initialize all objectives with 0 progress
        for (int i = 0; i < MaxObjectives; i++)
        {
            ObjectiveProgress[i] = 0;
            ObjectiveMax[i] = 1; // Default max of 1
        }
    }

    /// <summary>
    /// Write the quest state to the packet (72 bytes total) in the exact layout the client's
    /// CreateCharacterExtended parser (CVOGCharacter::DecodePacket @0x534bd0) reads. The active-objective
    /// id at +0x30 is what makes the mission render in the journal after a map transfer — see class remarks.
    /// </summary>
    public void Write(BinaryWriter writer)
    {
        writer.Write(MissionId);
        writer.Write(0); // +0x04 reserved/ignored by the client parser

        // +0x08: ten saved-state dwords the client copies into the mission's 0x30-byte extra-info object.
        // A newly granted mission initializes them to -1 (client's own default for an ungranted mission).
        for (var i = 0; i < 10; ++i)
            writer.Write(-1);

        var mission = AssetManager.Instance.GetMission(MissionId);
        var objective = mission != null
            && mission.Objectives.TryGetValue(ActiveObjectiveSequence, out var activeObjective)
                ? activeObjective
                : null;

        writer.Write(objective?.ObjectiveId ?? -1); // +0x30 global active-objective id (drives journal render)

        // +0x34: four objective progress floats (client's RestoreRequirements). Place the normalized
        // progress into each requirement's authored state slot; default slot 0 when none is authored.
        var slots = new float[4];
        if (objective != null)
        {
            var progress = ActiveObjectiveSequence < ObjectiveProgress.Length
                ? ObjectiveProgress[ActiveObjectiveSequence]
                : 0;
            var maximum = ActiveObjectiveSequence < ObjectiveMax.Length
                ? Math.Max(1, ObjectiveMax[ActiveObjectiveSequence])
                : 1;
            var normalized = Math.Clamp((float)progress / maximum, 0.0f, 1.0f);
            var authoredSlots = objective.Requirements
                .Select(requirement => (int)requirement.FirstStateSlot)
                .Where(slot => slot < slots.Length)
                .Distinct()
                .ToList();
            if (authoredSlots.Count == 0)
                authoredSlots.Add(0);
            foreach (var slot in authoredSlots)
                slots[slot] = normalized;
        }

        foreach (var slot in slots)
            writer.Write(slot);
        writer.Write(0); // +0x44 reserved/ignored by the client parser
    }

    public void PopulateFromAssets()
    {
        var mission = AssetManager.Instance.GetMission(MissionId);
        if (mission == null)
            return;

        // Missions can have far more than the 8-slot wire format (e.g. mission 3032 has 19 sequential
        // objectives). Size the runtime progress arrays to fit every objective sequence so that
        // indexing by ActiveObjectiveSequence is always safe; Write() still serializes only the first
        // MaxObjectives slots for the client wire format (72 bytes).
        var maxSeq = 0;
        foreach (var objective in mission.Objectives.Values)
            if (objective.Sequence > maxSeq)
                maxSeq = objective.Sequence;

        var capacity = Math.Max(MaxObjectives, maxSeq + 1);
        if (ObjectiveProgress.Length < capacity)
        {
            ObjectiveProgress = new int[capacity];
            ObjectiveMax = new int[capacity];
        }

        for (var i = 0; i < ObjectiveMax.Length; i++)
            ObjectiveMax[i] = 1;

        foreach (var objective in mission.Objectives.Values)
            ObjectiveMax[objective.Sequence] = objective.CompleteCount > 0 ? objective.CompleteCount : 1;
    }
}
