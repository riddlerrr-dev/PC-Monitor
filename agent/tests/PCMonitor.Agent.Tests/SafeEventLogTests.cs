using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

public sealed class SafeEventLogTests
{
    [Fact]
    public void AFailedWriteIsDroppedNotThrown()
    {
        // As at shut-down, when the event log service has already stopped.
        using var provider = new SafeEventLog(new ThrowingProvider());
        var logger = provider.CreateLogger("PCMonitor.Agent.AgentWorker");

        logger.Write(LogLevel.Information, "PC Monitor agent stopping");
        Assert.False(logger.IsEnabled(LogLevel.Information));
        Assert.Null(logger.BeginScope("scope"));
    }

    [Fact]
    public void WritesArePassedOn()
    {
        var log = new CapturedLog();
        using var provider = new SafeEventLog(new FixedProvider(log));
        var logger = provider.CreateLogger("PCMonitor.Agent.AgentWorker");

        logger.Write(LogLevel.Warning, "Hub unreachable");

        Assert.Equal((LogLevel.Warning, "Hub unreachable"), Assert.Single(log.Entries));
    }

    private sealed class ThrowingProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger();

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => throw new Win32Exception(1717); // RPC_S_UNKNOWN_IF, "The interface is unknown"

        public bool IsEnabled(LogLevel logLevel) => throw new Win32Exception(1717);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new Win32Exception(1717);
    }

    private sealed class FixedProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}
