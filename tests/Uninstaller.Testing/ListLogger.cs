using Microsoft.Extensions.Logging;

namespace Uninstaller.Testing;

/// <summary>One recorded log call.</summary>
public sealed record LogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

/// <summary>Thread-safe in-memory logger for assertions on diagnostic events.</summary>
public class ListLogger : ILogger
{
    private readonly Lock _gate = new();
    private readonly List<LogEntry> _entries = [];

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public IReadOnlyList<LogEntry> AtLevel(LogLevel level) => [.. Entries.Where(e => e.Level == level)];

    public IReadOnlyList<LogEntry> Warnings => AtLevel(LogLevel.Warning);

    public IReadOnlyList<LogEntry> Errors => AtLevel(LogLevel.Error);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        var entry = new LogEntry(logLevel, eventId, formatter(state, exception), exception);
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

/// <summary>Typed <see cref="ListLogger"/> for constructor injection.</summary>
public sealed class ListLogger<T> : ListLogger, ILogger<T>;
