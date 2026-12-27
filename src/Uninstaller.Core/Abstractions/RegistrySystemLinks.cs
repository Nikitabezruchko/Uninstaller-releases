namespace Uninstaller.Core.Abstractions;

/// <summary>The single definition of "system link", shared by Platform (F-003) and the fakes (ADR-009 p.6). Pure, no I/O.</summary>
public static class RegistrySystemLinks
{
    private const string Software = "SOFTWARE";
    private const string Classes = "Classes";
    private const string Wow6432Node = "WOW6432Node";

    private static readonly string[] MachineSoftwarePrefix = ["", "REGISTRY", "MACHINE", Software];

    /// <summary>
    /// True iff a link located at physicalSubKey (as a 64-bit process sees it, "WOW6432Node" spelled out) whose raw target is
    /// target belongs to the Windows registry layout:
    ///  1. CurrentUser  "Software\Classes"                  -> "\REGISTRY\USER\{currentUserSid}_Classes";
    ///  2. LocalMachine "SOFTWARE\WOW6432Node\Classes"      -> "\REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node";
    ///  3. LocalMachine "SOFTWARE\WOW6432Node\{P}"          -> "\REGISTRY\MACHINE\SOFTWARE\{P}",
    ///     P non-empty, first segment of P is not "Classes" (WOW64 shared keys);
    ///  4. LocalMachine "SOFTWARE\Classes\WOW6432Node\{P}"  -> "\REGISTRY\MACHINE\SOFTWARE\Classes\{P}", P non-empty.
    /// Segment-wise comparison, ordinal ignore case; any other form of target (trailing '\', extra segments, other hive) — false.
    /// </summary>
    public static bool IsSystemLink(RegistryHive hive, string physicalSubKey, string target, string currentUserSid)
    {
        ArgumentNullException.ThrowIfNull(physicalSubKey);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(currentUserSid);

        var location = physicalSubKey.Split('\\');
        var destination = target.Split('\\');
        if (location.Any(s => s.Length == 0) || destination.Length < 2 || destination[0].Length != 0 || destination.Skip(1).Any(s => s.Length == 0))
        {
            return false;
        }

        return hive switch
        {
            RegistryHive.CurrentUser =>
                currentUserSid.Length > 0
                && SegmentsEqual(location, ["Software", Classes])
                && SegmentsEqual(destination, ["", "REGISTRY", "USER", currentUserSid + "_Classes"]),
            RegistryHive.LocalMachine => IsMachineSystemLink(location, destination),
            _ => false,
        };
    }

    private static bool IsMachineSystemLink(string[] location, string[] destination)
    {
        // Rule 2: SOFTWARE\WOW6432Node\Classes -> \REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node.
        if (SegmentsEqual(location, [Software, Wow6432Node, Classes]))
        {
            return SegmentsEqual(destination, [.. MachineSoftwarePrefix, Classes, Wow6432Node]);
        }

        // Rule 3: SOFTWARE\WOW6432Node\{P} -> \REGISTRY\MACHINE\SOFTWARE\{P}, P[0] != Classes.
        if (location.Length > 2 && Is(location[0], Software) && Is(location[1], Wow6432Node))
        {
            var p = location[2..];
            return !Is(p[0], Classes) && SegmentsEqual(destination, [.. MachineSoftwarePrefix, .. p]);
        }

        // Rule 4: SOFTWARE\Classes\WOW6432Node\{P} -> \REGISTRY\MACHINE\SOFTWARE\Classes\{P}.
        if (location.Length > 3 && Is(location[0], Software) && Is(location[1], Classes) && Is(location[2], Wow6432Node))
        {
            return SegmentsEqual(destination, [.. MachineSoftwarePrefix, Classes, .. location[3..]]);
        }

        return false;
    }

    private static bool SegmentsEqual(string[] actual, string[] expected) =>
        actual.Length == expected.Length && actual.Zip(expected).All(pair => Is(pair.First, pair.Second));

    private static bool Is(string actual, string expected) => actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
