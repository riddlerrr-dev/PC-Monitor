using System.Reflection;
using System.Text.RegularExpressions;

namespace PCMonitor.Agent;

/// <summary>Names shared by the service, its install scripts and the event log, and the build's version.</summary>
internal static partial class AgentInfo
{
    /// <summary>The Windows service name, also used as the event-log source.</summary>
    public const string ServiceName = "PCMonitorAgent";

    /// <summary>What the agent sends if its own version can't be read.</summary>
    public const string FallbackVersion = "0.0.0";

    /// <summary>The version sent at each check-in, for example <c>0.1.0+1a2b3c4</c>.</summary>
    public static readonly string Version = FormatVersion(
        typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>
    /// Makes the build's version fit what the hub accepts: 1 to 32 characters from <c>0-9 A-Z a-z . + -</c>. The SDK
    /// appends the full 40-character commit hash after a <c>+</c>, so it is shortened to 7 characters.
    /// </summary>
    public static string FormatVersion(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
        {
            return FallbackVersion;
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        var version = plus < 0
            ? informational
            : informational[..plus] + "+" + informational[(plus + 1)..][..Math.Min(7, informational.Length - plus - 1)];
        version = version.TrimEnd('+');
        return VersionPattern().IsMatch(version) ? version : FallbackVersion;
    }

    [GeneratedRegex(@"^[0-9A-Za-z.+-]{1,32}\z")]
    private static partial Regex VersionPattern();
}
