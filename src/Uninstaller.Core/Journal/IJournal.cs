namespace Uninstaller.Core.Journal;

/// <summary>The action journal (S-18, F-005): append-only JSONL, one file per UTC month.</summary>
public interface IJournal
{
    /// <summary>
    /// Appends one record and flushes it to disk before returning success. Failures are returned, never swallowed (FR-9).
    /// Cancellation is honoured only before the write starts.
    /// </summary>
    /// <exception cref="ArgumentException">Synchronously: a null name/path/data item or an undefined enum value (programming error).</exception>
    Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Records with fromUtc &lt;= time &lt;= toUtc, chronological; damaged lines are skipped and counted.</summary>
    Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default);
}
