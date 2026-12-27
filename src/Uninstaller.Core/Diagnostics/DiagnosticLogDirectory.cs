using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Diagnostics;

/// <summary>
/// "&lt;data&gt;\logs" (F-086 FR-1, FR-8). The data directory and the logger are resolved lazily, only on the writer thread,
/// which breaks the cycle "DataDirectory logs -> file provider -> DataDirectory" in the container.
/// </summary>
public sealed class DiagnosticLogDirectory(Func<DataDirectory> data, IFileSystem files, TimeProvider time, Func<ILogger> log) : ILogDirectory
{
    public const string FolderName = "logs";

    public bool IsFolderUnsafe { get; private set; }

    public string? Prepare()
    {
        IsFolderUnsafe = false;
        try
        {
            var directory = data();
            if (!directory.TryPrepare())
            {
                return null;
            }

            var root = directory.RootPath;
            var logs = root.EndsWith('\\') ? root + FolderName : root + "\\" + FolderName;
            var entry = files.GetEntry(logs);
            if (entry is null)
            {
                files.CreateDirectory(logs);
            }
            else if (entry.IsReparsePoint || !entry.IsDirectory)
            {
                // No mutating call at all: neither the link nor its target is touched (S-13).
                IsFolderUnsafe = true;
                log().LogWarning("Log folder {Path} is a link or a file; the diagnostic log is disabled.", logs);
                return null;
            }

            LogRetention.Cleanup(files, logs, DateOnly.FromDateTime(time.GetLocalNow().DateTime), log());
            return logs;
        }
        catch (SystemIoException e)
        {
            log().LogWarning(e, "Log folder cannot be prepared; the diagnostic log is disabled.");
            return null;
        }
    }
}
