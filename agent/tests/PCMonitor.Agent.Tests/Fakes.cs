namespace PCMonitor.Agent.Tests;

/// <summary>Records shutdowns instead of shutting anything down.</summary>
internal sealed class FakePower : IPower
{
    public List<(int Seconds, string Reason)> Shutdowns { get; } = [];

    public int Cancels { get; private set; }

    /// <summary>Why the next calls fail, or null for success.</summary>
    public string? Failure { get; set; }

    public string? Shutdown(int seconds, string reason)
    {
        if (Failure is not null)
        {
            return Failure;
        }

        Shutdowns.Add((seconds, reason));
        return null;
    }

    public string? Cancel()
    {
        if (Failure is not null)
        {
            return Failure;
        }

        Cancels++;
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
}

internal sealed class FakeNetwork : INetworkStatus
{
    public bool IsAvailable { get; set; } = true;
}
