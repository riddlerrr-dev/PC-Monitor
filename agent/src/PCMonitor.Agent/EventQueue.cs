namespace PCMonitor.Agent;

/// <summary>
/// Events waiting for the hub (docs/decisions/0004-agent-enforcement.md, "Events"). Each gets an id and its trusted
/// time when it happens, and is saved straight away (atomically, in <c>events.json</c>), so it survives a shutdown. They
/// go to the hub in batches after each successful check-in, and each is removed once the hub has answered for it:
/// <c>stored</c>, <c>duplicate</c> or <c>rejected</c>. A failed send keeps them for next time. The queue has a cap;
/// when it is full, the oldest are dropped.
/// </summary>
internal sealed partial class EventQueue
{
    public const int Cap = 1000;
    public const int BatchSize = 100;
    public const int MaxMessage = 200;

    private readonly List<AgentEvent> _events;
    private readonly StateStore _store;
    private readonly ILogger _logger;
    private bool _lostLogged;
    private bool _saveFailedLogged;

    private EventQueue(StateStore store, ILogger logger, IEnumerable<AgentEvent> events)
    {
        _store = store;
        _logger = logger;
        _events = [.. events];
    }

    public int Count => _events.Count;

    public IReadOnlyList<AgentEvent> All => _events;

    /// <summary>The saved queue, or an empty one. <paramref name="problem"/> says why a saved one couldn't be used.</summary>
    public static EventQueue Load(StateStore store, ILogger logger, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(store);
        var saved = store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out problem);
        return new EventQueue(store, logger, (saved?.Events ?? []).TakeLast(Cap));
    }

    public void Add(string type, DateTimeOffset time, string message)
    {
        _events.Add(new AgentEvent
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = type,
            Time = TrustedClock.Iso(time),
            Message = message.Length > MaxMessage ? message[..(MaxMessage - 1)] + "…" : message,
        });
        if (_events.Count > Cap)
        {
            _events.RemoveRange(0, _events.Count - Cap);
            if (!_lostLogged)
            {
                LogLost(_logger, Cap);
                _lostLogged = true;
            }
        }

        Save();
    }

    /// <summary>The oldest events, at most a batch.</summary>
    public IReadOnlyList<AgentEvent> NextBatch() => _events.Take(BatchSize).ToList();

    /// <summary>Removes each event the hub has answered for. Returns how many were removed.</summary>
    public int Settle(IEnumerable<EventResult> results)
    {
        var done = results
            .Where(r => r.Status is "stored" or "duplicate" or "rejected")
            .Select(r => r.Id)
            .ToHashSet(StringComparer.Ordinal);
        var removed = _events.RemoveAll(e => done.Contains(e.Id));
        if (removed > 0)
        {
            if (_events.Count < Cap)
            {
                _lostLogged = false;
            }

            Save();
        }

        return removed;
    }

    /// <summary>Saves the queue. A failure is logged once and the events stay in memory, to be saved next time.</summary>
    public void Save()
    {
        try
        {
            _store.Save(StateStore.EventsFile, new EventFile { Events = _events }, AgentJson.Default.EventFile);
            _saveFailedLogged = false;
        }
        catch (IOException e)
        {
            if (!_saveFailedLogged)
            {
                LogSaveFailed(_logger, e.Message);
                _saveFailedLogged = true;
            }
        }
    }

    [LoggerMessage(44, LogLevel.Warning, "Some events were lost: more than {Cap} were waiting for the hub, so the oldest were dropped")]
    private static partial void LogLost(ILogger logger, int cap);

    [LoggerMessage(45, LogLevel.Warning, "Couldn't save the events waiting for the hub: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string reason);
}

/// <summary>
/// The messages from the hub that have been shown (or couldn't be), kept in <c>shown.json</c> until they expire. A lost
/// acknowledgement then gets the same answer again, and the message is never shown twice.
/// </summary>
internal sealed class ShownCommands
{
    private readonly List<ShownCommand> _shown;
    private readonly StateStore _store;

    private ShownCommands(StateStore store, IEnumerable<ShownCommand> shown)
    {
        _store = store;
        _shown = [.. shown];
    }

    public IReadOnlyList<ShownCommand> All => _shown;

    public static ShownCommands Load(StateStore store, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(store);
        var saved = store.Load(StateStore.ShownFile, AgentJson.Default.ShownFile, out problem);
        return new ShownCommands(store, saved?.Shown ?? []);
    }

    /// <summary>The answer given for this command, if it was handled before.</summary>
    public string? ResultFor(long id) => _shown.FirstOrDefault(s => s.Id == id)?.Result;

    /// <summary>Records the answer and saves it, before the acknowledgement is sent.</summary>
    public void Add(long id, string result, string expiresAt)
    {
        _shown.RemoveAll(s => s.Id == id);
        _shown.Add(new ShownCommand { Id = id, Result = result, ExpiresAt = expiresAt });
        Save();
    }

    /// <summary>Forgets commands that have expired: the hub won't send them again.</summary>
    public void Forget(DateTimeOffset now)
    {
        var removed = _shown.RemoveAll(s => !PlanCheck.TryUtc(s.ExpiresAt, out var expires) || expires <= now);
        if (removed > 0)
        {
            Save();
        }
    }

    public void Save() => _store.Save(StateStore.ShownFile, new ShownFile { Shown = _shown }, AgentJson.Default.ShownFile);
}
