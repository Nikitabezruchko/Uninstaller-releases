using System.Globalization;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Reports;

/// <summary>A text file of a report, oldest line first.</summary>
public sealed record ReportLog(string Name, IReadOnlyList<string> Lines);

/// <summary>
/// F-094 FR-3: the logs of the application and the journal of the last two days; only the tail of each. A part that cannot be
/// read is left out with a note.
/// </summary>
public sealed class ReportCollector(IFileSystem files, DataDirectory data, IJournal journal, TimeProvider time, FileLoggerProvider? log = null)
{
    internal const int MaxLogBytes = 8 * 1024 * 1024;
    internal const int MaxJournalRecords = 5000;

    public Task<IReadOnlyList<ReportLog>> CollectAsync(CancellationToken cancellationToken) =>
        Task.Run(() => CollectCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<ReportLog>> CollectCoreAsync(CancellationToken cancellationToken)
    {
        log?.Flush(TimeSpan.FromSeconds(1));
        var result = new List<ReportLog>();
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        foreach (var day in new[] { today.AddDays(-2), today.AddDays(-1), today })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = "app-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
            try
            {
                var path = data.RootPath.TrimEnd('\\') + "\\" + DiagnosticLogDirectory.FolderName + "\\" + name;
                if (files.GetEntry(path) is { IsDirectory: false, IsReparsePoint: false })
                {
                    result.Add(new ReportLog("logs/" + name, Tail(path, cancellationToken)));
                }
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                result.Add(new ReportLog("logs/" + name, [$"(not collected: {e.GetType().Name}: {e.Message})"]));
            }
        }

        try
        {
            var now = time.GetUtcNow();
            var read = await journal.ReadAsync(now.AddDays(-2), now.AddMinutes(1), cancellationToken).ConfigureAwait(false);
            var lines = read.Records.TakeLast(MaxJournalRecords).Select(r => JournalLineCodec.Encode(r.TimestampUtc, r.Entry)).ToList();
            if (lines.Count > 0)
            {
                result.Add(new ReportLog("journal.jsonl", lines));
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            result.Add(new ReportLog("journal.jsonl", [$"(not collected: {e.GetType().Name}: {e.Message})"]));
        }

        return result;
    }

    /// <summary>The last <see cref="MaxLogBytes"/> bytes, from a line start: a cut name must not survive the masking.</summary>
    private List<string> Tail(string path, CancellationToken cancellationToken)
    {
        var chunks = new Queue<byte[]>();
        long kept = 0;
        var cut = false;
        files.ReadChunks(path, chunk =>
        {
            chunks.Enqueue(chunk.ToArray());
            kept += chunk.Length;
            while (kept - chunks.Peek().Length >= MaxLogBytes)
            {
                kept -= chunks.Dequeue().Length;
                cut = true;
            }

            return !cancellationToken.IsCancellationRequested;
        });
        cancellationToken.ThrowIfCancellationRequested();

        var bytes = new byte[kept];
        var at = 0;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(bytes, at);
            at += chunk.Length;
        }

        var start = Math.Max(0, bytes.Length - MaxLogBytes);
        if (cut || start > 0)
        {
            var newLine = Array.IndexOf(bytes, (byte)'\n', start);
            start = newLine < 0 ? bytes.Length : newLine + 1;
        }

        return [.. Encoding.UTF8.GetString(bytes, start, bytes.Length - start)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];
    }
}
