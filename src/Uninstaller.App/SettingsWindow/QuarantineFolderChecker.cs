using System.IO;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062 FR-5: may the typed folder become the quarantine folder. First <see cref="ISafetyGuard.ValidateQuarantineFolder"/> (the window
/// repeats none of its rules), then the parent of the folder must already exist as a directory (P-13 / safety-1 note O-4: the quarantine
/// never creates a new parent with inherited rights). Runs off the UI thread; any failure of a check is a refusal (fail-closed).
/// </summary>
public sealed class QuarantineFolderChecker(ISafetyGuard guard, IFileSystem files, ILocalizer l, ILogger<QuarantineFolderChecker>? log = null)
{
    public Task<FolderCheck> CheckAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return Task.Run(() => Check(folder), cancellationToken);
    }

    private FolderCheck Check(string folder)
    {
        try
        {
            var verdict = guard.ValidateQuarantineFolder(folder);
            if (!verdict.IsAllowed)
            {
                return new FolderCheck(false, ReasonText(verdict.Reason));
            }

            // The folder the guard approved (normalized), when it says which; the typed text only if it does not.
            var approved = verdict.Target is FileSystemTarget { Path: var normalized } ? normalized.Value : folder.Trim();
            var parent = Path.GetDirectoryName(approved.TrimEnd('\\'));
            if (string.IsNullOrEmpty(parent))
            {
                return new FolderCheck(false, l["Settings.Folder.ParentMissing"]);
            }

            var entry = files.GetEntry(parent);
            return entry is { IsDirectory: true } ? FolderCheck.Ok : new FolderCheck(false, l["Settings.Folder.ParentMissing"]);
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "The quarantine folder '{Folder}' could not be checked; it is refused.", folder);
            return new FolderCheck(false, l["Settings.Folder.CheckFailed"]);
        }
    }

    internal string ReasonText(SafetyReason reason) => reason switch
    {
        SafetyReason.CheckFailed => l["Settings.Folder.CheckFailed"],
        SafetyReason.NotNormalizable => l["Settings.FolderReason.NotNormalizable"],
        SafetyReason.AmbiguousCaseName => l["Settings.FolderReason.NotNormalizable"],
        SafetyReason.VolumeRoot => l["Settings.FolderReason.VolumeRoot"],
        SafetyReason.ProtectedFolder => l["Settings.FolderReason.Protected"],
        SafetyReason.InsideProtectedFolder => l["Settings.FolderReason.Protected"],
        SafetyReason.QuarantineMarker => l["Settings.FolderReason.Protected"],
        SafetyReason.NotOnSystemVolume => l["Settings.FolderReason.NotSystemVolume"],
        SafetyReason.UnsupportedVolume => l["Settings.FolderReason.NotSystemVolume"],
        SafetyReason.DriveAlias => l["Settings.FolderReason.NotSystemVolume"],
        SafetyReason.InsideQuarantine => l["Settings.FolderReason.InsideQuarantine"],
        SafetyReason.TargetIsReparsePoint => l["Settings.FolderReason.Link"],
        SafetyReason.ReparsePointInPath => l["Settings.FolderReason.Link"],
        _ => l["Settings.FolderReason.Other"],
    };
}
