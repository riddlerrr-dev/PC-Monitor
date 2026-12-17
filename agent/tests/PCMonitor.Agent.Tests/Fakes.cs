namespace PCMonitor.Agent.Tests;

/// <summary>Records shutdowns instead of shutting anything down.</summary>
internal sealed class FakePower : IPower
{
    /// <summary>The reason given with each shutdown sent.</summary>
    public List<string> Shutdowns { get; } = [];

    /// <summary>Why the next calls fail, or null for success.</summary>
    public string? Failure { get; set; }

    public string? Shutdown(string reason)
    {
        if (Failure is not null)
        {
            return Failure;
        }

        Shutdowns.Add(reason);
        return null;
    }
}

/// <summary>Records messages instead of showing them.</summary>
internal sealed class FakeScreen : IMessenger
{
    public List<(string Text, TimeSpan Timeout)> Shown { get; } = [];

    public MessageResult Result { get; set; } = MessageResult.Shown;

    public MessageResult Show(string text, TimeSpan timeout)
    {
        if (Result == MessageResult.Shown)
        {
            Shown.Add((text, timeout));
        }

        return Result;
    }

    /// <summary>Who is at the screen, signed in and unlocked; null for nobody (or locked).</summary>
    public string? Person { get; set; } = "1:Child";

    public string? WhoIsAtScreen() => Result == MessageResult.NobodyThere ? null : Person;
}

/// <summary>Windows' log of Modern Standby: whether it says the PC went into standby.</summary>
internal sealed class FakeStandbyLog : IStandbyLog
{
    public bool? Entered { get; set; } = true;

    public List<TimeSpan> Asked { get; } = [];

    public bool? EnteredStandbyWithin(TimeSpan within)
    {
        Asked.Add(within);
        return Entered;
    }
}

internal sealed class FakeNetwork : INetworkStatus
{
    public bool IsAvailable { get; set; } = true;
}
