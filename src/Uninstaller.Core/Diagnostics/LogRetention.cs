using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Diagnostics;

/// <summary>
/// Rotation of the application's OWN log files (F-086 FR-8). This is not the removal of program leftovers: it does not go through
/// the quarantine, SafetyGuard or the removal executor (SAFETY S-12 does not apply to service files; see the F-086 spec, "Safety").
/// The protection is structural: a strict file name, one directory level, no links, one primitive — IFileSystem.DeleteFile —
/// which itself refuses links (LinkInPath / WrongEntryType). This is the only place in Core.Diagnostics allowed to call it
/// (an architecture test checks that).
/// </summary>
internal static partial class LogRetention
{
    internal const int KeepDays = 14;

    /// <summary>Deletes the files "app-YYYYMMDD.log" of "logsDir" older than <see cref="KeepDays"/> days. Returns how many were deleted.</summary>
    internal static int Cleanup(IFileSystem files, string logsDir, DateOnly today, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(logsDir);
        ArgumentNullException.ThrowIfNull(log);

        IReadOnlyList<FileSystemEntry> entries;
        try
        {
            entries = files.EnumerateDirectory(logsDir); // one level only; refuses a link as logsDir itself
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Log cleanup skipped: {Directory} cannot be listed.", logsDir);
            return 0;
        }

        var deleted = 0;
        foreach (var entry in entries)
        {
            if (entry.IsDirectory || entry.IsReparsePoint || !TryParseDate(entry.Name, out var date))
            {
                continue;
            }

            if (today.DayNumber - date.DayNumber <= KeepDays)
            {
                continue; // also every "future" date
            }

            try
            {
                files.DeleteFile(entry.Path);
                deleted++;
            }
            catch (SystemIoException e)
            {
                log.LogWarning(e, "Old log file {File} was not deleted.", entry.Path);
            }
        }

        return deleted;
    }

    /// <summary>True only for the exact lower-case "app-YYYYMMDD.log" with a real calendar date.</summary>
    internal static bool TryParseDate(string name, out DateOnly date)
    {
        date = default;
        return NamePattern().IsMatch(name)
            && DateOnly.TryParseExact(name.AsSpan(4, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    [GeneratedRegex(@"^app-[0-9]{8}\.log\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
