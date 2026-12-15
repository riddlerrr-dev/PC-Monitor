namespace PCMonitor.Agent;

/// <summary>Names shared by the service, its install scripts and the event log.</summary>
internal static class AgentInfo
{
    /// <summary>The Windows service name, also used as the event-log source.</summary>
    public const string ServiceName = "PCMonitorAgent";

    /// <summary>The title of messages shown to the signed-in user.</summary>
    public const string MessageTitle = "PC Monitor (test)";
}
