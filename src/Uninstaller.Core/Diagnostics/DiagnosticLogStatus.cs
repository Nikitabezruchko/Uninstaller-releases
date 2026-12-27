namespace Uninstaller.Core.Diagnostics;

public enum DiagnosticLogStatus
{
    NotStarted,
    Active,
    DisabledDirectoryUnusable,
    DisabledLogsFolderUnsafe,
    DisabledWriteFailed,
}
