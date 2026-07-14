namespace AutoCore.Sector.Network;

using AutoCore.Game.Constants;
using AutoCore.Game.Managers;
using AutoCore.Game.TNL;
using AutoCore.Sector.Config;
using AutoCore.Utils;
using AutoCore.Utils.Server;
using AutoCore.Utils.Threading;
using AutoCore.Utils.Timer;
using System.Net;

public partial class SectorServer : BaseServer, ILoopable
{
    public const int MainLoopTime = 100; // Milliseconds

    public SectorConfig Config { get; private set; } = new();
    public IPAddress PublicAddress { get; private set; }
    public MainLoop Loop { get; }
    public Timer Timer { get; } = new();
    public override bool IsRunning => Loop != null && Loop.Running;
    public TNLInterface Interface { get; private set; }
    private readonly object _interfaceLock = new();

    public SectorServer()
        : base("Sector")
    {
        Loop = new MainLoop(this, MainLoopTime);

        RegisterCommands();
    }

    public void Setup(SectorConfig config)
    {
        Logger.WriteLog(LogType.Initialize, "Setting up the Sector server...");

        if (config != null)
            Config = config;

        Logger.WriteLog(LogType.Initialize, "Initializing the TNL interface...");
        Interface = new TNLInterface(Config.GameConfig.Port, true)
        {
            AllowVersionMismatch = Config.GameConfig.AllowVersionMismatch,
            ExpectedVersion = Config.GameConfig.ExpectedVersion > 0 ? Config.GameConfig.ExpectedVersion : TNLInterface.Version
        };

        Logger.WriteLog(LogType.Initialize, "Initializing the network...");
        PublicAddress = IPAddress.Parse(Config.GameConfig.PublicAddress);

        Logger.WriteLog(LogType.Initialize, "The Sector server has been setup!");
    }

    public void MainLoop(long delta)
    {
        Timer.Update(delta);
        TriggerManager.Instance.Update(delta);
        SpawnManager.Instance.Update(delta);

        if (Interface == null)
            return;

        lock (_interfaceLock)
        {
            if (Interface == null)
                return;

            // [ADOPTION GATE] Master OFF (default) → skip the entire adopted NPC-AI/ghost/pose engine so
            // MainLoop stays byte/cadence-identical to comb-r2. Our unconditional heartbeat above
            // (Timer/TriggerManager/SpawnManager) and the SectorCombatTick fold below are untouched.
            // Delete the `if` (keep the body) once #14/#15 is validated always-on.
            if (AutoCore.Game.Npc.NpcEngineToggle.Enabled)
            {
                MapManager.Instance.RebucketAllGrids();
                if (AutoCore.Game.Diagnostics.WireIsolationLevers.EnableNpcAiTick)
                    MapManager.Instance.TickNpcs(System.Environment.TickCount64, (float)delta / 1000f);
                MapManager.Instance.ForcePathVehiclePoseDirty();

                // Per-connection player-vehicle pose dead-reckoning (isolated per COID; additive to combat fold).
                var poseDt = SectorPlayerPoseTick.ClampPoseDtSeconds(delta);
                var poseEntries = new List<(long Coid, Action AdvancePose)>(Interface.MapConnections.Count);
                foreach (var kvp in Interface.MapConnections)
                {
                    var poseConn = kvp.Value;
                    var poseCoid = poseConn != null ? poseConn.GetPlayerCOID() : kvp.Key;
                    poseEntries.Add((poseCoid, () => poseConn?.CurrentCharacter?.CurrentVehicle?.AdvanceNetworkPose(poseDt)));
                }
                SectorPlayerPoseTick.ProcessAll(poseEntries);
            }

            Interface.Pulse();

            // Server-side combat tick: decouple firing from VehicleMoved packet arrival rate.
            // This fixes "clicking fires faster than holding" when the client sends fewer movement packets while stationary.
            // SS-02: isolate per connection so one bad vehicle cannot skip others and failures are logged.
            // NOTE: our pool regen (UpdatePools) is folded INTO the per-COID lambda so it is also exception-isolated
            // and is not dropped by SCAR's SS-02 rewrite.
            var combatEntries = new List<(long Coid, Action ProcessCombat)>(Interface.MapConnections.Count);
            foreach (var kvp in Interface.MapConnections)
            {
                var conn = kvp.Value;
                var coid = conn != null ? conn.GetPlayerCOID() : kvp.Key;
                combatEntries.Add((coid, () =>
                {
                    var veh = conn?.CurrentCharacter?.CurrentVehicle;
                    if (veh == null)
                        return;
                    veh.UpdatePools(delta);     // shield/power regen + heat dissipation (3000ms heartbeat cadence)
                    veh.ProcessCombatIfFiring();
                }));
            }
            SectorCombatTick.ProcessAll(combatEntries);
        }
    }

    public bool Start()
    {
        // If no config file has been found, these values are 0 by default
        if (Config.GameConfig.Port == 0)
        {
            Logger.WriteLog(LogType.Error, "Invalid config values!");
            return false;
        }

        Loop.Start();

        Logger.WriteLog(LogType.Network, "*** Listening for clients on port {0}", Config.GameConfig.Port);

        return true;
    }

    public void Shutdown()
    {
        Logger.WriteLog(LogType.None, "Shutting down the server...");

        lock (_interfaceLock)
        {
            Interface.Close();
            Interface = null;
        }

        Loop.Stop();

        Logger.WriteLog(LogType.None, "The server was shut down!");
    }
}
