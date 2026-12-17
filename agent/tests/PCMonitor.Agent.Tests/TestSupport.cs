using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

/// <summary>
/// Time the tests move by hand: the PC's clock (<see cref="Now"/>), and the counter that setting the clock doesn't
/// change (<see cref="Counter"/>: time since Windows started, as <see cref="AgentTime"/> gives it).
/// </summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    /// <summary>As if Windows had started 30 seconds ago, so the agent's start counts as the PC switching on.</summary>
    public TimeSpan Counter { get; set; } = TimeSpan.FromSeconds(30);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => Now;

    public override long GetTimestamp() => Counter.Ticks;

    /// <summary>Time passes: the clock and the counter both move on.</summary>
    public void Advance(TimeSpan by)
    {
        Now += by;
        Counter += by;
    }

    /// <summary>Someone sets the PC's clock: only the clock changes.</summary>
    public void SetClock(DateTimeOffset to) => Now = to;
}

/// <summary>Randomness that always gives the same value; 0.5 means no jitter at all.</summary>
internal sealed class FixedRandom(double value) : Random
{
    public override double NextDouble() => value;
}

/// <summary>Collects every log message, so tests can check what was (and wasn't) logged.</summary>
internal sealed class CapturedLog : ILogger<AgentWorker>, ILogger<NetworkWatch>, ILogger<ScreenMessenger>, ILogger<WakeSignal>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    public string All => string.Join('\n', Entries.Select(e => e.Message));
}

/// <summary>A temporary folder, deleted afterwards.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "pcmonitor-agent-tests", Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true); // deletes links themselves, never what they point to
        }
        catch (IOException)
        {
            // Left for the system's temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
    }
}

internal static class TestFiles
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;

    /// <summary>
    /// The owner rule as on the PC (SYSTEM and Administrators), plus whoever runs the tests: on a development PC the
    /// tests aren't elevated, so the files they make are owned by the developer.
    /// </summary>
    public static FileTrust Trust { get; } = new(
        [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), Me],
        $"{FileTrust.FileSddl}(A;;FA;;;{Me.Value})");

    public static StateStore Store(string folder) => new(folder, Trust);

    /// <summary>The shared sample plan, a real plan from the hub (tests/test_agent_plan_fixture.py).</summary>
    public static byte[] SamplePlan() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "plan.json"));

    /// <summary>A self-signed certificate with a new ECDSA P-256 key, as the hub makes.</summary>
    public static X509Certificate2 Certificate(string name = "PC Monitor hub")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows' TLS needs the key in a key store, so the certificate goes through a PFX.
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>Runs a cmd.exe command (mklink has no .NET equivalent for junctions and hard links).</summary>
    public static void Cmd(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c " + arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"cmd {arguments} failed: {output}");
    }
}

/// <summary>
/// A test that needs an elevated (administrator) process, because it uses the backup and restore privileges. On CI
/// (where <c>CI</c> is set) it always runs, and fails if CI isn't elevated, so it can never be skipped there without
/// anyone noticing. On a development PC without elevation it is skipped.
/// </summary>
internal sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        if (!Elevation.IsElevated && Environment.GetEnvironmentVariable("CI") is null)
        {
            Skip = "Needs an elevated (administrator) process; CI runs it.";
        }
    }
}

internal static class Elevation
{
    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static void Require() =>
        Assert.True(IsElevated, "These tests must run elevated: on CI they may not be skipped (docs/decisions/0003).");
}

internal static class LoggerTestExtensions
{
    /// <summary>Writes one plain message, without the analyzers' objection to LogInformation in hot paths.</summary>
    public static void Write(this ILogger logger, LogLevel level, string message) =>
        logger.Log(level, default, message, null, static (s, _) => s);
}
