using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Storage;

namespace Uninstaller.App.Diagnostics;

/// <summary>Where the log files are, for the error dialog. No I/O.</summary>
public interface ILogLocation
{
    string LogsPath { get; }
}

public sealed class LogLocation(DataDirectory data) : ILogLocation
{
    public string LogsPath => data.RootPath + "\\" + DiagnosticLogDirectory.FolderName;
}
