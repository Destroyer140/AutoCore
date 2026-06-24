namespace AutoCore.Game.Constants;

/// <summary>
/// Mission objective delta state sent in ObjectiveState (0x2071) packets.
/// Matches GenesisSharp MissionObjectiveState / client journal expectations.
/// </summary>
public enum MissionObjectiveState : byte
{
    None = 0,
    New = 1,
    Update = 2,
    Delete = 3,
}