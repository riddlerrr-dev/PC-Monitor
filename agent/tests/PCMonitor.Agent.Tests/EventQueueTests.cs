namespace PCMonitor.Agent.Tests;

public sealed class EventQueueTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _folder = new();
    private readonly CapturedLog _log = new();

    public void Dispose() => _folder.Dispose();

    private EventQueue Load()
    {
        var queue = EventQueue.Load(TestFiles.Store(_folder.Path), _log, out var problem);
        Assert.Null(problem);
        return queue;
    }

    private static EventResult Result(AgentEvent e, string status) => new() { Id = e.Id, Status = status };

    [Fact]
    public void EventsAreSavedStraightAwayAndSurviveARestart()
    {
        var queue = Load();
        queue.Add("power_on", Now, "PC turned on");
        queue.Add("warning", Now.AddMinutes(5), "Warning sent: PC will shut down in 15 minutes");

        var again = Load();
        Assert.Equal(2, again.Count);
        Assert.Equal("power_on", again.All[0].Type);
        Assert.Equal("2026-12-15T17:00:00Z", again.All[0].Time);
        Assert.Equal("2026-12-15T17:05:00Z", again.All[1].Time);
        Assert.NotEqual(again.All[0].Id, again.All[1].Id);
    }

    [Fact]
    public void LongMessagesAreCut()
    {
        var queue = Load();
        queue.Add("warning", Now, new string('x', 500));
        Assert.Equal(EventQueue.MaxMessage, queue.All[0].Message.Length);
        Assert.EndsWith("…", queue.All[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BatchesAreTheOldestHundred()
    {
        var queue = Load();
        for (var i = 0; i < 250; i++)
        {
            queue.Add("warning", Now.AddSeconds(i), $"event {i}");
        }

        var batch = queue.NextBatch();
        Assert.Equal(EventQueue.BatchSize, batch.Count);
        Assert.Equal("event 0", batch[0].Message);
        Assert.Equal("event 99", batch[^1].Message);
    }

    [Fact]
    public void EachEventIsRemovedOnceTheHubHasAnsweredForIt()
    {
        var queue = Load();
        foreach (var type in new[] { "a", "b", "c", "d", "e" })
        {
            queue.Add(type, Now, type);
        }

        var events = queue.NextBatch();
        var removed = queue.Settle(
        [
            Result(events[0], "stored"),
            Result(events[1], "duplicate"),
            Result(events[2], "rejected"),
            Result(events[3], "something new"), // an answer it doesn't know: kept, to try again
        ]);
        Assert.Equal(3, removed);
        Assert.Equal(["d", "e"], queue.All.Select(e => e.Type));
        Assert.Equal(["d", "e"], Load().All.Select(e => e.Type)); // saved
    }

    [Fact]
    public void AFailedSendKeepsEverything()
    {
        var queue = Load();
        queue.Add("power_on", Now, "PC turned on");
        Assert.Equal(0, queue.Settle([]));
        Assert.Equal(1, Load().Count);
    }

    [Fact]
    public void WhenFullTheOldestAreDroppedAndThatIsLoggedOnce()
    {
        var queue = Load();
        for (var i = 0; i < EventQueue.Cap + 5; i++)
        {
            queue.Add("warning", Now.AddSeconds(i), $"event {i}");
        }

        Assert.Equal(EventQueue.Cap, queue.Count);
        Assert.Equal("event 5", queue.All[0].Message);
        Assert.Single(_log.Entries, e => e.Message.Contains("Some events were lost", StringComparison.Ordinal));
        Assert.Equal(EventQueue.Cap, Load().Count);
    }

    [Fact]
    public void AnUntrustedEventsFileIsNotUsed()
    {
        File.WriteAllText(_folder.File(StateStore.EventsFile), "{ not json");
        var queue = EventQueue.Load(TestFiles.Store(_folder.Path), _log, out var problem);
        Assert.NotNull(problem);
        Assert.Equal(0, queue.Count);
    }
}

public sealed class ShownCommandsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private ShownCommands Load() => ShownCommands.Load(TestFiles.Store(_folder.Path), out _);

    [Fact]
    public void AnAnswerIsKeptSoALostAcknowledgementGetsItAgain()
    {
        var shown = Load();
        Assert.Null(shown.ResultFor(7));
        shown.Add(7, "shown", TrustedClock.Iso(Now.AddHours(1)));
        shown.Add(8, "not_shown", TrustedClock.Iso(Now.AddHours(1)));

        var again = Load();
        Assert.Equal("shown", again.ResultFor(7));
        Assert.Equal("not_shown", again.ResultFor(8));
    }

    [Fact]
    public void ExpiredCommandsAreForgotten()
    {
        var shown = Load();
        shown.Add(1, "shown", TrustedClock.Iso(Now.AddMinutes(-1)));
        shown.Add(2, "shown", TrustedClock.Iso(Now.AddMinutes(1)));
        shown.Add(3, "shown", "not a time");
        shown.Forget(Now);
        Assert.Equal([2L], shown.All.Select(s => s.Id));
        Assert.Equal([2L], Load().All.Select(s => s.Id));
    }
}
