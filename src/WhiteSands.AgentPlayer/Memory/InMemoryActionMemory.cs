namespace WhiteSands.AgentPlayer.Memory;

/// <summary>
/// In-memory log of actions. A new <see cref="AgentServer"/> starts empty.
/// The optional SQLite package writes the same rows to disk.
/// </summary>
public sealed class InMemoryActionMemory : IActionMemory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Log> _sessions = new();

    public void Record(string sessionId, string character, DoneAction entry)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var log))
            {
                _sessions[sessionId] = log = new Log();
            }

            log.Recent.Enqueue(entry);
            while (log.Recent.Count > ActionMemory.MaxDone)
            {
                log.Older = DoneAction.Fold(log.Older, log.Recent.Dequeue());
            }
        }
    }

    public IReadOnlyList<DoneAction> Done(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var log))
            {
                return Array.Empty<DoneAction>();
            }

            var done = new List<DoneAction>();
            if (log.Older != null)
            {
                done.Add(log.Older);
            }

            done.AddRange(log.Recent);
            return done;
        }
    }

    public void Forget(string sessionId)
    {
        lock (_gate)
        {
            _sessions.Remove(sessionId);
        }
    }

    public void Dispose()
    {
    }

    private sealed class Log
    {
        public Queue<DoneAction> Recent { get; } = new();

        public DoneAction? Older { get; set; }
    }
}
