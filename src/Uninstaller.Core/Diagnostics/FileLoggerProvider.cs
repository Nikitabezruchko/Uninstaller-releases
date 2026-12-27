using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Diagnostics;

/// <summary>
/// The diagnostic file log (F-086). Calling a logger only puts a record into a bounded queue (no I/O, NFR-1); one background
/// thread, started on the first record, prepares the directory, writes the start record and then the queue, one
/// "app-YYYYMMDD.log" per local date. Any write error silently disables the log until the next run (FR-6); the queue is then
/// just drained. Nothing here ever throws into the caller.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private const int QueueCapacity = 10_000;
    private const long DayLimitBytes = 50L * 1024 * 1024;

    private readonly IFileSystem _files;
    private readonly ILogDirectory _directory;
    private readonly TimeProvider _time;
    private readonly StartupInfo _info;
    private readonly Channel<Record> _queue = Channel.CreateBounded<Record>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // with TryWrite: a full queue returns false, the record is dropped and not counted
            SingleReader = true,
            SingleWriter = false,
        });

    private readonly Lock _startGate = new();
    private readonly object _progressGate = new();
    private Thread? _writer;
    private long _enqueued;
    private long _processed;
    private volatile bool _disposed;
    private volatile DiagnosticLogStatus _status = DiagnosticLogStatus.NotStarted;

    // Writer-thread state.
    private string? _logsDirectory;
    private DateOnly _day;
    private string? _dayPath;
    private long _dayBytes;
    private bool _limitReached;
    private bool _startRecordWritten;

    public FileLoggerProvider(IFileSystem files, ILogDirectory directory, TimeProvider time, StartupInfo info)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(info);
        _files = files;
        _directory = directory;
        _time = time;
        _info = info;
    }

    public DiagnosticLogStatus Status => _status;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>Waits until everything queued so far is written (or dropped). False — the timeout came first. Safe from any thread.</summary>
    public bool Flush(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        lock (_progressGate)
        {
            var target = _enqueued;
            while (_processed < target)
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0 || _writer is null)
                {
                    return _processed >= target;
                }

                Monitor.Wait(_progressGate, (int)Math.Min(left, int.MaxValue));
            }

            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Flush(TimeSpan.FromSeconds(2));
        _disposed = true;
        _queue.Writer.TryComplete();
    }

    private void Enqueue(Record record)
    {
        if (_disposed)
        {
            return;
        }

        EnsureWriter();
        lock (_progressGate)
        {
            if (!_queue.Writer.TryWrite(record))
            {
                return; // queue full: the record is dropped, never blocks the caller
            }

            _enqueued++;
        }
    }

    private void EnsureWriter()
    {
        if (_writer is not null)
        {
            return;
        }

        lock (_startGate)
        {
            if (_writer is not null)
            {
                return;
            }

            var thread = new Thread(WriterLoop) { IsBackground = true, Name = "Uninstaller.DiagnosticLog" };
            _writer = thread;
            thread.Start();
        }
    }

    private void WriterLoop()
    {
        try
        {
            Initialize();
            var reader = _queue.Reader;
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var record))
                {
                    Process(record);
                }
            }
        }
        catch (Exception e)
        {
            // The log must never take the process down; the rest is just drained.
            _status = DiagnosticLogStatus.DisabledWriteFailed;
            Debug.WriteLine($"Diagnostic log writer stopped: {e.GetType().Name}: {e.Message}");
            DrainAfterFailure();
        }
    }

    private void Initialize()
    {
        string? logs;
        try
        {
            logs = _directory.Prepare();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Diagnostic log directory failed: {e.GetType().Name}: {e.Message}");
            logs = null;
        }

        if (logs is null)
        {
            _status = _directory.IsFolderUnsafe ? DiagnosticLogStatus.DisabledLogsFolderUnsafe : DiagnosticLogStatus.DisabledDirectoryUnusable;
            Debug.WriteLine($"Diagnostic log is disabled: {_status}.");
            return;
        }

        _logsDirectory = logs;
        _status = DiagnosticLogStatus.Active;
    }

    private void Process(Record record)
    {
        try
        {
            if (_status == DiagnosticLogStatus.Active)
            {
                Write(record);
            }
        }
        catch (Exception e)
        {
            _status = DiagnosticLogStatus.DisabledWriteFailed;
            Debug.WriteLine($"Diagnostic log write failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            lock (_progressGate)
            {
                _processed++;
                Monitor.PulseAll(_progressGate);
            }
        }
    }

    private void DrainAfterFailure()
    {
        while (_queue.Reader.TryRead(out _))
        {
            lock (_progressGate)
            {
                _processed++;
            }
        }

        lock (_progressGate)
        {
            _processed = _enqueued;
            Monitor.PulseAll(_progressGate);
        }
    }

    private void Write(Record record)
    {
        var day = DateOnly.FromDateTime(record.Time.DateTime);
        if (_dayPath is null || day != _day)
        {
            OpenDay(day);
        }

        if (_dayBytes >= DayLimitBytes)
        {
            if (!_limitReached)
            {
                _limitReached = true;
                WriteLines(LogRecordFormatter.Format(
                    record.Time, LogLevel.Warning, typeof(FileLoggerProvider).FullName!, default, "Daily log size limit reached; further records of this day are dropped.", null));
            }

            return;
        }

        if (!_startRecordWritten)
        {
            _startRecordWritten = true;
            var start = FormatStartup();
            WriteLines(LogRecordFormatter.Format(record.Time, LogLevel.Information, typeof(FileLoggerProvider).FullName!, default, start, null));
        }

        WriteLines(LogRecordFormatter.Format(record.Time, record.Level, record.Category, record.EventId, record.Message, record.Exception));
    }

    private void OpenDay(DateOnly day)
    {
        _day = day;
        _dayPath = Join(_logsDirectory!, "app-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        _dayBytes = _files.GetEntry(_dayPath)?.Length ?? 0;
        _limitReached = false;
    }

    private void WriteLines(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            _files.AppendLine(_dayPath!, line);
            _dayBytes += Encoding.UTF8.GetByteCount(line) + 1;
        }
    }

    private string FormatStartup() => string.Create(
        CultureInfo.InvariantCulture,
        $"Start: app {_info.AppVersion}; {_info.OsDescription}; {(_info.Is64BitProcess ? "64-bit" : "32-bit")} process; elevated={_info.IsElevated}");

    private static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;

    private readonly record struct Record(DateTimeOffset Time, LogLevel Level, string Category, EventId EventId, string Message, Exception? Exception);

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            try
            {
                owner.Enqueue(new Record(owner._time.GetLocalNow(), logLevel, category, eventId, formatter(state, exception), exception));
            }
            catch (Exception e)
            {
                Debug.WriteLine($"Diagnostic log call failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
