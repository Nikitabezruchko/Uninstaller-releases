using System.Globalization;

namespace Uninstaller.Core.Updates;

/// <summary>Exactly "X.Y.Z" of ASCII digits (F-081 FR-3: versions are compared by number).</summary>
public readonly record struct AppVersion(int Major, int Minor, int Patch) : IComparable<AppVersion>
{
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = default;
        var parts = text?.Split('.');
        if (parts is not { Length: 3 }
            || !TryPart(parts[0], out var major) || !TryPart(parts[1], out var minor) || !TryPart(parts[2], out var patch))
        {
            return false;
        }

        version = new AppVersion(major, minor, patch);
        return true;
    }

    /// <summary>The application's own InformationalVersion: the "-pre" and "+commit" tails are cut.</summary>
    public static bool TryParseInformational(string? text, out AppVersion version)
    {
        var end = text?.IndexOfAny(['+', '-']) ?? -1;
        return TryParse(end < 0 ? text : text![..end], out version);
    }

    public int CompareTo(AppVersion other) => (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    private static bool TryPart(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
