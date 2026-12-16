using Microsoft.Extensions.Logging.EventLog;

namespace PCMonitor.Agent;

/// <summary>
/// The Windows event log, but a write that fails is dropped instead of thrown. A failed log write must never stop the
/// agent: at shut-down (and in Safe Mode) the event log service can stop before the agent does, and its writes then
/// fail with "The interface is unknown". The local <see cref="FileLog"/> drops failed writes in the same way.
/// </summary>
internal sealed class SafeEventLog(ILoggerProvider inner) : ILoggerProvider
{
    public SafeEventLog(EventLogSettings settings)
        : this(new EventLogLoggerProvider(settings))
    {
    }

    public ILogger CreateLogger(string categoryName) => new Logger(inner.CreateLogger(categoryName));

    public void Dispose() => inner.Dispose();

#pragma warning disable CA1031 // Whatever the logger throws, the agent must carry on.
    private sealed class Logger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            try
            {
                return inner.BeginScope(state);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            try
            {
                return inner.IsEnabled(logLevel);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception)
            {
                // Dropped.
            }
        }
    }
#pragma warning restore CA1031
}
