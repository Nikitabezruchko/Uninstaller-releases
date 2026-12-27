using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Shell;

/// <summary>
/// F-078 / SAFETY S-12 "own keys of the application": the only two keys of the Explorer context menu item, under HKCU. The paths are
/// constants; nothing takes them as a parameter. Deleted by the settings switch and by the uninstaller of the application
/// (<c>MaintenanceCommand</c>, F-090 FR-8).
/// </summary>
internal static class ExplorerMenuKeys
{
    private const string Verb = "Uninstaller.6F1D2C3A.Uninstall";
    private const string Root = @"Software\Classes\SystemFileAssociations";

    public const RegistryHive Hive = RegistryHive.CurrentUser;
    public const RegistryView View = RegistryView.Registry64;
    public const string ExeKey = Root + @"\.exe\shell\" + Verb;
    public const string LnkKey = Root + @"\.lnk\shell\" + Verb;

    public static IReadOnlyList<string> All { get; } = [ExeKey, LnkKey];

    private static readonly string[][] Segments = [ExeKey.Split('\\'), LnkKey.Split('\\')];

    /// <summary>One of the two keys or anything below it (S-04). Both views of HKCU\Software\Classes are one key, so a WOW6432Node
    /// segment in the path does not hide it.</summary>
    public static bool Covers(RegistryPath key)
    {
        if (key.Hive != Hive)
        {
            return false;
        }

        var segments = key.Segments.Where(s => !s.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)).ToList();
        return Segments.Any(own => segments.Count >= own.Length
            && own.Select((s, i) => s.Equals(segments[i], StringComparison.OrdinalIgnoreCase)).All(same => same));
    }
}
