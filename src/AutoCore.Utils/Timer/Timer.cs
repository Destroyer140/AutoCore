namespace AutoCore.Utils.Timer;

public class Timer
{
    private readonly Dictionary<string, TimedItem> _timedItems = new();

    public void Add(string name, long timer, bool repeating, Action action)
    {
        lock (_timedItems)
            _timedItems[name] = new TimedItem(name, timer, repeating, action);
    }

    public void Remove(string name)
    {
        lock (_timedItems)
            _timedItems.Remove(name);
    }

    public void Update(long delta)
    {
        // Snapshot before iterating: a fired Action is free to call Add/Remove on THIS SAME Timer
        // (e.g. a one-shot trigger-delay callback that schedules another delayed fire while handling
        // a reaction cascade). Enumerating the live dictionary while that happens throws
        // "Collection was modified" and takes the whole server down (hit via the v212 ActivateDelay
        // trigger-delay feature: a deferred cascade discovering another trigger that also needs
        // deferring re-enters Add() from inside this foreach).
        KeyValuePair<string, TimedItem>[] snapshot;
        lock (_timedItems)
            snapshot = _timedItems.Count == 0 ? Array.Empty<KeyValuePair<string, TimedItem>>() : new List<KeyValuePair<string, TimedItem>>(_timedItems).ToArray();

        List<string> toRemove = null;

        foreach (var item in snapshot)
        {
            if (item.Value.Update(delta))
            {
                item.Value.Action?.Invoke();

                if (!item.Value.Repeating)
                {
                    toRemove ??= new();

                    toRemove.Add(item.Key);
                }
            }
        }

        if (toRemove == null)
            return;

        lock (_timedItems)
        {
            foreach (var key in toRemove)
                _timedItems.Remove(key);
        }
    }

    public void Schedule(string name, long timer)
    {
        lock (_timedItems)
            if (_timedItems.TryGetValue(name, out var value))
                value.Schedule(timer);
    }

    public void ResetTimer(string name)
    {
        lock (_timedItems)
        {
            if (_timedItems.TryGetValue(name, out var value))
                value.ResetTimer();
        }
    }
}
