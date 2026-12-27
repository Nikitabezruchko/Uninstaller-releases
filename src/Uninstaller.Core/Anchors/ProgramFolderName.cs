using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// The strict answer to "is this folder named after the program": its exact name (F-010), or the publisher's folder and this one together
/// ("Oracle\VirtualBox" of "Oracle VirtualBox"). One common word is not enough here: "GitHub CLI" is not the folder of "GitHub Copilot CLI".
/// </summary>
internal static class ProgramFolderName
{
    public static bool IsExact(NameProfile name, NormalizedPath folder)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.IsVolumeRoot || SharedFolderNames.Contains(folder.Name))
        {
            return false;
        }

        if (name.Match(folder.Name, NameSubject.Directory).Kind == NameMatchKind.ExactProgramName)
        {
            return true;
        }

        return folder.Parent is { IsVolumeRoot: false } parent && name.ExactName is { } exact
            && NameWords.Compact(parent.Name + folder.Name).Equals(NameWords.Compact(exact), StringComparison.OrdinalIgnoreCase);
    }
}
