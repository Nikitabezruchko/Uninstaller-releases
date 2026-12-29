using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>
/// P-102: the disk pill of a program. Read from the already known install folder only (the disk is never asked), and shown
/// only when the programs of the catalog sit on more than one disk.
/// </summary>
internal static class DriveLabels
{
    /// <summary>"C" for a folder that starts with a drive letter; null when the folder is unknown or is something else (UNC, a variable).</summary>
    public static string? Of(ProgramData data)
    {
        var path = (data.InstallLocation?.Value ?? "").AsSpan().Trim().TrimStart('"');
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
            ? char.ToUpperInvariant(path[0]).ToString()
            : null;
    }

    public static bool AreSeveral(IEnumerable<InstalledProgram> programs) =>
        programs.Select(p => Of(p.Data)).OfType<string>().Distinct().Skip(1).Any();
}
