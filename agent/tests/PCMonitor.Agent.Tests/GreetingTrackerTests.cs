namespace PCMonitor.Agent.Tests;

public class GreetingTrackerTests
{
    [Fact]
    public void EachSignInIsGreetedOnce()
    {
        var tracker = new GreetingTracker();
        var child = new SessionInfo(1, SessionState.Active, "Child");
        Assert.True(tracker.IsNew(child));
        tracker.MarkDone(child);
        Assert.False(tracker.IsNew(child));
        Assert.False(tracker.IsNew(child with { UserName = "CHILD" }));
    }

    [Fact]
    public void SameSessionWithAnotherUserIsNew()
    {
        var tracker = new GreetingTracker();
        tracker.MarkDone(new SessionInfo(1, SessionState.Active, "Admin"));
        Assert.True(tracker.IsNew(new SessionInfo(1, SessionState.Active, "Child")));
    }

    [Fact]
    public void SwitchingAwayAndBackDoesNotGreetAgain()
    {
        var tracker = new GreetingTracker();
        var child = new SessionInfo(1, SessionState.Active, "Child");
        tracker.MarkDone(child);
        tracker.KeepOnly([child with { State = SessionState.Disconnected }]);
        Assert.False(tracker.IsNew(child));
    }

    [Fact]
    public void EndedSignInsAreForgotten()
    {
        var tracker = new GreetingTracker();
        tracker.MarkDone(new SessionInfo(1, SessionState.Active, "Child"));
        tracker.MarkDone(new SessionInfo(2, SessionState.Active, "Admin"));
        tracker.KeepOnly([new SessionInfo(2, SessionState.Active, "Admin")]);
        Assert.Equal(1, tracker.Count);
    }
}
