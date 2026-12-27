using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Journal;

/// <summary>
/// "&lt;data directory&gt;\journal\YYYY-MM.jsonl" (F-005, ADR-005 p.2). Writes are serialized by one semaphore; the time is
/// taken inside it, so the line order is the completion order (FR-8). Every line is flushed by <see cref="IFileSystem.AppendLine"/>.
/// </summary>
public sealed class FileJournal : IJournal, IDisposable
{
    private const string DirectoryName = "journal";

    private readonly IFileSystem _files;
    private readonly DataDirectory _dataDirectory;
    private readonly TimeProvider _time;
    private readonly ILogger<FileJournal> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Files known to end with "\n" since this process last wrote to them (FR-12). Guarded by the semaphore.</summary>
    private readonly HashSet<string> _terminated = new(StringComparer.OrdinalIgnoreCase);

    public FileJournal(IFileSystem files, DataDirectory dataDirectory, TimeProvider time, ILogger<FileJournal> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _dataDirectory = dataDirectory;
        _time = time;
        _logger = logger;
    }

    public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
    {
        Validate(entry);
        return Task.Run(
            async () =>
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // From here on the write is not cancelled.
                    return WriteCore(entry);
                }
                finally
                {
                    _gate.Release();
                }
            },
            cancellationToken);
    }

    public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadCoreAsync(fromUtc, toUtc, cancellationToken), cancellationToken);

    public void Dispose() => _gate.Dispose();

    private JournalWriteResult WriteCore(JournalEntry entry)
    {
        if (!_dataDirectory.TryPrepare())
        {
            _logger.LogError("Journal: the data directory is unusable; the record of {Kind} is not written.", entry.Kind);
            return new JournalWriteResult(IoErrorKind.AccessDenied);
        }

        var now = _time.GetUtcNow();
        var line = JournalLineCodec.Encode(now, entry);
        var directory = JournalDirectory();
        var path = FilePath(directory, now);
        try
        {
            // Inherits the protected ACL of the data directory (FR-1).
            _files.CreateDirectory(directory);
            if (!_terminated.Contains(path))
            {
                JsonLines.TerminateLastLine(_files, path);
                _terminated.Add(path);
            }

            _files.AppendLine(path, line);
            return JournalWriteResult.Success;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            // After a failure the file may end in the middle of a line: check again before the next write (FR-12).
            _terminated.Remove(path);
            var kind = e is SystemIoException io ? io.Kind : IoErrorKind.Other;
            _logger.LogError(e, "Journal: cannot write the record of {Kind} to {Path}: {Reason}", entry.Kind, path, e.Message);
            return new JournalWriteResult(kind);
        }
    }

    private async Task<JournalReadResult> ReadCoreAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken)
    {
        if (fromUtc > toUtc)
        {
            return JournalReadResult.Empty;
        }

        // Reading changes nothing on disk: no TryPrepare. Anything but plain directories — nothing to read.
        var from = fromUtc.ToUniversalTime();
        var to = toUtc.ToUniversalTime();
        List<string> files;
        try
        {
            var directory = JournalDirectory();
            if (_files.GetEntry(_dataDirectory.RootPath) is not { IsDirectory: true, IsReparsePoint: false }
                || _files.GetEntry(directory) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return JournalReadResult.Empty;
            }

            // Only the month files that exist and fall into the period, oldest first (no probing month by month).
            files = MonthFiles(_files.EnumerateDirectory(directory), MonthIndex(from), MonthIndex(to));
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogError(e, "Journal: the journal directory cannot be read: {Reason}", e.Message);
            return JournalReadResult.Empty;
        }

        var records = new List<JournalRecord>();
        var unreadable = new List<string>();
        var skipped = 0;
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] content;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                content = _files.ReadAllBytes(path);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                continue;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                _logger.LogError(e, "Journal: cannot read {Path}: {Reason}", path, e.Message);
                unreadable.Add(path);
                continue;
            }
            finally
            {
                _gate.Release();
            }

            skipped += ParseLines(content, from, to, records);
        }

        if (skipped > 0)
        {
            _logger.LogWarning("Journal: {Count} damaged line(s) skipped while reading.", skipped);
        }

        return new JournalReadResult(records, skipped, unreadable);
    }

    /// <summary>Lines are split by the byte '\n' and decoded one by one (bad UTF-8 spoils one line only). Returns the skipped count.</summary>
    private static int ParseLines(byte[] content, DateTimeOffset from, DateTimeOffset to, List<JournalRecord> records)
    {
        var skipped = 0;
        foreach (var line in JsonLines.Split(content))
        {
            var bytes = line.Bytes.Span;
            var record = JsonLines.IsValidUtf8(bytes) ? JournalLineCodec.TryDecode(bytes) : null;
            if (record is null)
            {
                skipped++;
            }
            else if (record.TimestampUtc >= from && record.TimestampUtc <= to)
            {
                records.Add(record);
            }
        }

        return skipped;
    }

    /// <summary>A malformed entry is a programming error, reported synchronously (never written as a code nobody can read).</summary>
    private static void Validate(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RequireDefined(entry.Kind, nameof(entry.Kind));
        RequireDefined(entry.Result, nameof(entry.Result));
        if (entry.Program is { } program && program.Name is null)
        {
            throw new ArgumentException("Program.Name is null.", nameof(entry));
        }

        if (entry.Target is { } target)
        {
            RequireDefined(target.Type, "Target.Type");
            if (target.Path is null)
            {
                throw new ArgumentException("Target.Path is null.", nameof(entry));
            }

            if (target.View is { } view)
            {
                RequireDefined(view, "Target.View");
            }
        }

        if (entry.Data is null || entry.Data.Any(pair => pair.Key is null || pair.Value is null))
        {
            throw new ArgumentException("Data is null or has a null key or value.", nameof(entry));
        }
    }

    private static void RequireDefined<T>(T value, string name)
        where T : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(nameof(JournalEntry), value, $"{name} is not a defined value.");
        }
    }

    /// <summary>Plain files named "yyyy-MM.jsonl" whose month index is within [first, last], ascending.</summary>
    private static List<string> MonthFiles(IReadOnlyList<FileSystemEntry> entries, int first, int last) =>
        [.. entries
            .Where(e => !e.IsDirectory && !e.IsReparsePoint)
            .Select(e => (e.Path, Month: ParseMonth(e.Name)))
            .Where(f => f.Month is { } month && month >= first && month <= last)
            .OrderBy(f => f.Month)
            .Select(f => f.Path)];

    /// <summary>Month index (year * 12 + month - 1) of "yyyy-MM.jsonl", or null for any other name.</summary>
    private static int? ParseMonth(string name) =>
        name.Length == 13 && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && name[4] == '-'
        && int.TryParse(name.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        && int.TryParse(name.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
        && year >= 1 && month is >= 1 and <= 12
            ? (year * 12) + month - 1
            : null;

    private static int MonthIndex(DateTimeOffset utc) => (utc.Year * 12) + utc.Month - 1;

    private string JournalDirectory() => _dataDirectory.RootPath + "\\" + DirectoryName;

    private static string FilePath(string directory, DateTimeOffset utc) =>
        $"{directory}\\{utc.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture)}.jsonl";
}
