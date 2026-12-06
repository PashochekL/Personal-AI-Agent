namespace AiAgent.Api;

/// <summary>Short-lived, task-scoped UI notifications; never stores skill contents.</summary>
public sealed class TaskSkillNotifications
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _tasks = new(StringComparer.Ordinal);
    private const int MaxTasks = 1000;
    private const int MaxEvents = 512;
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private sealed class Entry
    {
        public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
        public List<string> Names { get; } = [];
    }

    public void Add(string taskId, string name)
    {
        lock (_gate)
        {
            var cutoff = DateTimeOffset.UtcNow - Retention;
            foreach (var key in _tasks.Where(pair => pair.Value.Updated < cutoff).Select(pair => pair.Key).ToArray()) _tasks.Remove(key);
            if (!_tasks.TryGetValue(taskId, out var entry))
            {
                if (_tasks.Count >= MaxTasks) _tasks.Remove(_tasks.MinBy(pair => pair.Value.Updated).Key);
                _tasks[taskId] = entry = new Entry();
            }
            entry.Updated = DateTimeOffset.UtcNow;
            if (entry.Names.Count < MaxEvents) entry.Names.Add(name);
        }
    }

    public string[] Get(string taskId)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(taskId, out var entry)) return [];
            if (entry.Updated < DateTimeOffset.UtcNow - Retention) { _tasks.Remove(taskId); return []; }
            return entry.Names.ToArray();
        }
    }
}
