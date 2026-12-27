namespace Uninstaller.Core.Abstractions;

/// <summary>
/// The single definition of how a registry view addresses a physical key (ADR-009 p.8), shared by Platform and the fakes.
/// Pure, no I/O. The result is the physical subkey as a 64-bit process sees it ("WOW6432Node" spelled out), links NOT resolved:
/// WOW64 shared keys (App Paths, RegisteredApplications, ...) are system links and are resolved by the walk (RegistrySystemLinks).
/// Verified against the real WOW64 redirector by F-003 contract tests.
/// </summary>
public static class RegistryViewMapping
{
    private const string Software = "SOFTWARE";
    private const string Classes = "Classes";
    private const string SoftwareWow6432Node = "WOW6432Node";
    private const string ClassesWow6432Node = "Wow6432Node";

    /// <summary>Subkeys of HKLM\SOFTWARE\Classes and HKCU\Software\Classes that the 32-bit view redirects to Classes\Wow6432Node.
    /// Every other subkey of Classes is shared by both views.</summary>
    public static IReadOnlyList<string> RedirectedClassesKeys { get; } = ["CLSID", "DirectShow", "Interface", "Media Type", "MediaFoundation"];

    /// <summary>
    /// Registry64: subKey unchanged.
    /// Registry32, LocalMachine:
    ///   "SOFTWARE[\WOW6432Node]"                 -> "SOFTWARE\WOW6432Node";
    ///   "SOFTWARE[\WOW6432Node]\Classes[\T]"      -> "SOFTWARE\Classes" + ClassesTail(T);
    ///   "SOFTWARE[\WOW6432Node]\R" (R[0]!=Classes)-> "SOFTWARE\WOW6432Node\R";  anything outside SOFTWARE — unchanged.
    /// Registry32, CurrentUser: "Software\Classes[\T]" -> "Software\Classes" + ClassesTail(T); everything else unchanged.
    /// ClassesTail(T): "" if T is empty; T if T[0] is "Wow6432Node"; "\Wow6432Node\" + T if T[0] is in RedirectedClassesKeys;
    /// "\" + T otherwise. Segment comparison — ordinal ignore case; inserted segments use the stored Windows spelling.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Undefined hive or view.</exception>
    /// <exception cref="ArgumentException">subKey has a leading/trailing '\' or an empty segment.</exception>
    public static string ToPhysical(RegistryHive hive, RegistryView view, string subKey)
    {
        if (!Enum.IsDefined(hive))
        {
            throw new ArgumentOutOfRangeException(nameof(hive), hive, "Undefined registry hive.");
        }

        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view), view, "Undefined registry view.");
        }

        ArgumentNullException.ThrowIfNull(subKey);
        if (subKey.Length == 0)
        {
            return subKey;
        }

        var segments = subKey.Split('\\');
        if (segments.Any(s => s.Length == 0))
        {
            throw new ArgumentException($"subKey must not have leading/trailing '\\' or empty segments: '{subKey}'.", nameof(subKey));
        }

        if (view == RegistryView.Registry64)
        {
            return subKey;
        }

        return hive == RegistryHive.LocalMachine ? MachineView32(segments, subKey) : UserView32(segments, subKey);
    }

    private static string MachineView32(string[] segments, string subKey)
    {
        if (!Is(segments[0], Software))
        {
            return subKey;
        }

        var rest = segments.Length > 1 && Is(segments[1], SoftwareWow6432Node) ? segments[2..] : segments[1..];
        if (rest.Length == 0)
        {
            return $@"{segments[0]}\{SoftwareWow6432Node}";
        }

        if (Is(rest[0], Classes))
        {
            return $@"{segments[0]}\{rest[0]}{ClassesTail(rest[1..])}";
        }

        return $@"{segments[0]}\{SoftwareWow6432Node}\{string.Join('\\', rest)}";
    }

    private static string UserView32(string[] segments, string subKey)
    {
        if (segments.Length < 2 || !Is(segments[0], "Software") || !Is(segments[1], Classes))
        {
            return subKey;
        }

        return $@"{segments[0]}\{segments[1]}{ClassesTail(segments[2..])}";
    }

    private static string ClassesTail(string[] tail)
    {
        if (tail.Length == 0)
        {
            return string.Empty;
        }

        var joined = string.Join('\\', tail);
        if (Is(tail[0], ClassesWow6432Node))
        {
            return @"\" + joined;
        }

        return RedirectedClassesKeys.Any(k => Is(tail[0], k)) ? $@"\{ClassesWow6432Node}\{joined}" : @"\" + joined;
    }

    private static bool Is(string actual, string expected) => actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
