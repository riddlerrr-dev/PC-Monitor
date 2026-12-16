using System.Globalization;
using System.Text;

namespace PCMonitor.Agent;

/// <summary>
/// A small text log in <c>C:\ProgramData\PCMonitor\logs</c>, capped in size: <c>agent.log</c> rolls over at 1 MB and
/// the 5 newest files are kept. Nothing is written until the data folder has been locked down, so the log never goes
/// into a folder someone else controls. Writing the log never stops the agent: a failed write is dropped.
/// </summary>
internal sealed class FileLog : ILoggerProvider
{
    public const string FileName = "agent.log";
    public const long MaxFileBytes = 1024 * 1024;
    public const int FilesKept = 5;

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly long _maxBytes;
    private string? _folder;

    public FileLog(TimeProvider time)
        : this(time, MaxFileBytes)
    {
    }

    internal FileLog(TimeProvider time, long maxBytes)
    {
        _time = time;
        _maxBytes = maxBytes;
    }

    /// <summary>Starts writing to <paramref name="folder"/>, once it is known to be safe.</summary>
    public void Start(string folder)
    {
        Directory.CreateDirectory(folder);
        lock (_lock)
        {
            _folder = folder;
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
        lock (_lock)
        {
            _folder = null;
        }
    }

    internal void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var line = new StringBuilder()
            .Append(_time.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            .Append(' ').Append(Level(level)).Append(' ').Append(ShortName(category)).Append(": ").Append(message);
        if (exception is not null)
        {
            // The type and message only: exception texts here never hold a token, code or reply.
            line.Append(" (").Append(exception.GetType().Name).Append(": ").Append(exception.Message).Append(')');
        }

        line.Append("\r\n");
        var bytes = Encoding.UTF8.GetBytes(line.ToString());
        lock (_lock)
        {
            if (_folder is null)
            {
                return;
            }

            try
            {
                var path = Path.Combine(_folder, FileName);
                var info = new FileInfo(path);
                if (info.Exists && info.Length + bytes.Length > _maxBytes)
                {
                    Roll(_folder);
                }

                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes);
            }
            catch (IOException)
            {
                // Dropped: the log must never stop the agent.
            }
            catch (UnauthorizedAccessException)
            {
                // As above.
            }
        }
    }

    /// <summary>agent.log becomes agent.1.log, agent.1.log becomes agent.2.log, and so on; the oldest is deleted.</summary>
    private static void Roll(string folder)
    {
        string Name(int i) => Path.Combine(folder, i == 0 ? FileName : $"agent.{i}.log");
        File.Delete(Name(FilesKept - 1));
        for (var i = FilesKept - 2; i >= 0; i--)
        {
            if (File.Exists(Name(i)))
            {
                File.Move(Name(i), Name(i + 1), overwrite: true);
            }
        }
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        _ => "CRIT ",
    };

    private static string ShortName(string category) =>
        category[(category.LastIndexOf('.') + 1)..];

    private sealed class Logger(FileLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (IsEnabled(logLevel))
            {
                log.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
