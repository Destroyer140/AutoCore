namespace AutoCore.Game.Managers;

using AutoCore.Utils.Memory;

/// <summary>
/// Owns the creature-respawn timer. NPC spawn points schedule a delayed population refill here when one of
/// their creatures dies (RespawnTime-driven), mirroring CVOGSpawnPoint::CreateAIList's StartRespawn. Ticked
/// from SectorServer.MainLoop, the same idiom as <see cref="TriggerManager"/> (its own Timer + Update).
/// </summary>
public class SpawnManager : Singleton<SpawnManager>
{
    private readonly AutoCore.Utils.Timer.Timer _timer = new();

    public void Update(long delta) => _timer.Update(delta);

    /// <summary>Schedule a spawn-point refill after <paramref name="delayMs"/>. Re-scheduling the same key
    /// resets its timer, so several deaths at one point collapse into a single refill after the last kill.</summary>
    public void ScheduleRespawn(string key, long delayMs, System.Action refill)
        => _timer.Add(key, delayMs, false, refill);

    public void Cancel(string key) => _timer.Remove(key);
}
