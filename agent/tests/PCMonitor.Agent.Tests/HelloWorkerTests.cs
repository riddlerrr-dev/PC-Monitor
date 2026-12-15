using System.ComponentModel;
using Microsoft.Extensions.Logging.Abstractions;

namespace PCMonitor.Agent.Tests;

public class HelloWorkerTests
{
    private sealed class FakeSessions : ISessionApi
    {
        public List<SessionInfo> Sessions { get; } = [];
        public uint Console { get; set; } = SessionPicker.NoConsoleSession;
        public int Error { get; set; }
        public bool ListFails { get; set; }
        public List<(uint Session, string Title, string Text)> Sent { get; } = [];

        public uint ConsoleSessionId() => Console;

        public IReadOnlyList<SessionInfo> ListSessions() =>
            ListFails ? throw new Win32Exception(5) : Sessions.ToList();

        public int SendMessage(uint sessionId, string title, string message)
        {
            Sent.Add((sessionId, title, message));
            return Error;
        }
    }

    private static HelloWorker Worker(FakeSessions sessions) =>
        new(NullLogger<HelloWorker>.Instance, sessions, TimeProvider.System, () => TimeSpan.FromSeconds(30));

    [Fact]
    public void ShowsOneMessagePerSignIn()
    {
        var fake = new FakeSessions();
        var worker = Worker(fake);

        worker.Check(); // nobody at the screen
        Assert.Empty(fake.Sent);

        fake.Sessions.Add(new SessionInfo(1, SessionState.Active, "Child"));
        fake.Console = 1;
        worker.Check();
        worker.Check();
        Assert.Single(fake.Sent);
        Assert.Equal((1u, AgentInfo.MessageTitle), (fake.Sent[0].Session, fake.Sent[0].Title));

        // Fast user switching: Admin signs in at the screen, then Child switches back.
        fake.Sessions[0] = fake.Sessions[0] with { State = SessionState.Disconnected };
        fake.Sessions.Add(new SessionInfo(2, SessionState.Active, "Admin"));
        fake.Console = 2;
        worker.Check();
        fake.Sessions[0] = fake.Sessions[0] with { State = SessionState.Active };
        fake.Sessions[1] = fake.Sessions[1] with { State = SessionState.Disconnected };
        fake.Console = 1;
        worker.Check();
        Assert.Equal([1u, 2u], fake.Sent.Select(s => s.Session));
    }

    [Fact]
    public void AFailedMessageIsNotRetriedEveryFewSeconds()
    {
        var fake = new FakeSessions { Error = 5, Console = 1 };
        fake.Sessions.Add(new SessionInfo(1, SessionState.Active, "Child"));
        var worker = Worker(fake);
        worker.Check();
        worker.Check();
        Assert.Single(fake.Sent);
    }

    [Fact]
    public void ListingFailureIsSurvived()
    {
        var fake = new FakeSessions { ListFails = true, Console = 1 };
        Worker(fake).Check();
        Assert.Empty(fake.Sent);
    }

    [Theory]
    [InlineData(1, "1 second")]
    [InlineData(23, "23 seconds")]
    [InlineData(119, "119 seconds")]
    [InlineData(600, "10 minutes")]
    [InlineData(10_800, "3 hours")]
    public void MessageSaysWhenItStarted(int seconds, string after)
    {
        var startedAt = new DateTimeOffset(2026, 12, 15, 16, 5, 0, TimeSpan.Zero);
        var text = HelloWorker.MessageText(startedAt, TimeSpan.FromSeconds(seconds));
        Assert.Equal($"The PC Monitor test service is running.\n\nIt started at 16:05, {after} after Windows started.", text);
    }
}
