namespace AutoCore.Sector.Network;

using AutoCore.Game.Diagnostics;
using AutoCore.Utils;
using AutoCore.Utils.Commands;

public partial class SectorServer
{
    private void RegisterCommands()
    {
        CommandProcessor.RegisterCommand("sector.exit", ProcessExitCommand);
        // Live wire-isolation lever control (no rebuild): wire list|set <Name> <0|1>|reset|diag|help.
        CommandProcessor.RegisterCommand("wire", parts => WireIsolationLevers.HandleConsoleCommand(parts));
        CommandProcessor.RegisterCommand("sector.wire", parts => WireIsolationLevers.HandleConsoleCommand(parts));
    }

    private void ProcessExitCommand(string[] parts)
    {
        var minutes = 0;

        if (parts.Length > 1)
            minutes = int.Parse(parts[1]);

        Timer.Add("exit", minutes * 60000, false, Shutdown);

        Logger.WriteLog(LogType.Command, $"Exiting the server in {minutes} minute(s).");
    }
}
