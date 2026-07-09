namespace AutoCore.Game.Structures;

using AutoCore.Game.Managers;

/// <summary>
/// Represents a player's current quest/mission state.
/// The client expects 72 bytes per quest in CreateCharacterExtendedPacket.
///
/// Structure (72 bytes total) - Partially reverse-engineered:
/// - Offset 0:  Mission ID (4 bytes, int)
/// - Offset 4:  Active Objective Sequence (1 byte)
/// - Offset 5:  State/Flags (1 byte)
/// - Offset 6:  Padding (2 bytes)
/// - Offset 8:  Objective progress data (64 bytes - 8 objectives x 8 bytes each)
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
    /// Write the quest state to the packet (72 bytes total).
    /// </summary>
    public void Write(BinaryWriter writer)
    {
        // Mission ID (4 bytes)
        writer.Write(MissionId);

        // Active objective sequence (1 byte)
        writer.Write(ActiveObjectiveSequence);

        // State/Flags (1 byte)
        writer.Write(State);

        // Padding (2 bytes)
        writer.Write((short)0);

        // Objective progress data (64 bytes = 8 objectives x 8 bytes)
        for (int i = 0; i < MaxObjectives; i++)
        {
            writer.Write(ObjectiveProgress[i]);  // 4 bytes
            writer.Write(ObjectiveMax[i]);       // 4 bytes
        }

        // Total: 4 + 1 + 1 + 2 + 64 = 72 bytes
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
