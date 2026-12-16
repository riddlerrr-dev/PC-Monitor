namespace PCMonitor.Agent;

/// <summary>
/// How long to wait before the next check-in. About every 30 seconds while it works. When the hub can't be reached,
/// a growing wait (15, 30, 60, 120, then at most 240 seconds), so a PC that is offline doesn't hammer the network,
/// back to 30 seconds as soon as a check-in works. When the hub refuses the token (401), slowly: an admin has to pair
/// again, so there is no hurry. Every wait has some randomness, so many PCs don't stay in step.
/// </summary>
internal sealed class Backoff(Random random)
{
    public static readonly TimeSpan Normal = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(240);
    public static readonly TimeSpan Refused = TimeSpan.FromMinutes(5);

    /// <summary>The fraction of randomness after a success, and after a failure.</summary>
    public const double NormalJitter = 0.1;
    public const double RetryJitter = 0.2;

    /// <summary>Check-ins that have failed in a row.</summary>
    public int Failures { get; private set; }

    public TimeSpan AfterSuccess()
    {
        Failures = 0;
        return Jitter(Normal, NormalJitter);
    }

    public TimeSpan AfterFailure()
    {
        Failures++;
        return Jitter(RetryBase(Failures), RetryJitter);
    }

    public TimeSpan AfterRefused()
    {
        Failures = 0;
        return Jitter(Refused, RetryJitter);
    }

    /// <summary>Starts the growing wait again, for example when the network has just come back.</summary>
    public void Reset() => Failures = 0;

    /// <summary>The wait before randomness after <paramref name="failures"/> failures in a row.</summary>
    public static TimeSpan RetryBase(int failures)
    {
        var doublings = Math.Clamp(failures - 1, 0, 10);
        var wait = FirstRetry * Math.Pow(2, doublings);
        return wait < MaxRetry ? wait : MaxRetry;
    }

    private TimeSpan Jitter(TimeSpan wait, double fraction) =>
        wait * (1 + (fraction * ((random.NextDouble() * 2) - 1)));
}
