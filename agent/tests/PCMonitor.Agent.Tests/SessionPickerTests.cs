namespace PCMonitor.Agent.Tests;

public class SessionPickerTests
{
    private static readonly SessionInfo Services = new(0, SessionState.Disconnected, "");

    [Fact]
    public void ShowsToThePersonAtTheScreen()
    {
        var child = new SessionInfo(1, SessionState.Active, "Child");
        Assert.Equal(child, SessionPicker.AtScreen([Services, child], consoleSessionId: 1));
    }

    [Fact]
    public void NobodySignedInAtTheSignInScreen()
    {
        var signInScreen = new SessionInfo(1, SessionState.Connected, "");
        Assert.Null(SessionPicker.AtScreen([Services, signInScreen], consoleSessionId: 1));
    }

    [Fact]
    public void NoSessionAttachedToTheScreen()
    {
        var child = new SessionInfo(1, SessionState.Active, "Child");
        Assert.Null(SessionPicker.AtScreen([Services, child], SessionPicker.NoConsoleSession));
    }

    [Fact]
    public void FastUserSwitchingPicksWhoeverIsAtTheScreen()
    {
        var child = new SessionInfo(1, SessionState.Disconnected, "Child");
        var parent = new SessionInfo(2, SessionState.Active, "Parent");
        Assert.Equal(parent, SessionPicker.AtScreen([Services, child, parent], consoleSessionId: 2));
    }

    [Fact]
    public void SwitchingBackPicksTheChildAgain()
    {
        var child = new SessionInfo(1, SessionState.Active, "Child");
        var parent = new SessionInfo(2, SessionState.Disconnected, "Parent");
        Assert.Equal(child, SessionPicker.AtScreen([Services, child, parent], consoleSessionId: 1));
    }

    [Fact]
    public void RemoteDesktopSessionIsIgnored()
    {
        var console = new SessionInfo(1, SessionState.Active, "Child");
        var remote = new SessionInfo(3, SessionState.Active, "Admin");
        Assert.Equal(console, SessionPicker.AtScreen([Services, remote, console], consoleSessionId: 1));
    }

    [Fact]
    public void ScreenSessionMissingFromTheList()
    {
        var child = new SessionInfo(1, SessionState.Active, "Child");
        Assert.Null(SessionPicker.AtScreen([Services, child], consoleSessionId: 5));
    }

    [Fact]
    public void ActiveButWithoutAUserName()
    {
        var odd = new SessionInfo(1, SessionState.Active, "  ");
        Assert.Null(SessionPicker.AtScreen([Services, odd], consoleSessionId: 1));
    }

    [Theory]
    [InlineData(false, "1:Child")]
    [InlineData(true, null)]
    public void WhoIsAtScreenLeavesOutALockedScreen(bool locked, string? expected)
    {
        var api = new FakeSessionApi([Services, new SessionInfo(1, SessionState.Active, "Child")], console: 1, locked);
        Assert.Equal(expected, new ScreenMessenger(api, new CapturedLog()).WhoIsAtScreen());
    }

    [Fact]
    public void WithTheScreenOffNothingIsShownAndNobodyIsThere()
    {
        // Found on the test laptop: boxes shown during Modern Standby were still up, out of date, on waking.
        var api = new FakeSessionApi([Services, new SessionInfo(1, SessionState.Active, "Child")], console: 1, locked: false);
        var messenger = new ScreenMessenger(api, new CapturedLog(), () => true);
        Assert.Equal(MessageResult.NobodyThere, messenger.Show("This PC will shut down in 5 minutes", TimeSpan.FromMinutes(4)));
        Assert.Null(messenger.WhoIsAtScreen());
    }

    [Fact]
    public void WhoIsAtScreenIsNobodyAtTheSignInScreen()
    {
        var api = new FakeSessionApi([Services, new SessionInfo(1, SessionState.Connected, "")], console: 1, locked: false);
        Assert.Null(new ScreenMessenger(api, new CapturedLog()).WhoIsAtScreen());
    }

    private sealed class FakeSessionApi(IReadOnlyList<SessionInfo> sessions, uint console, bool locked) : ISessionApi
    {
        public uint ConsoleSessionId() => console;

        public IReadOnlyList<SessionInfo> ListSessions() => sessions;

        public bool IsLocked(uint sessionId) => locked;

        public int SendMessage(uint sessionId, string title, string message, int timeoutSeconds) => 0;
    }
}
