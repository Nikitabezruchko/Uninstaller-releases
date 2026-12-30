using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>The shared registry places of F-031 FR-1.</summary>
internal enum SharedLocation
{
    None,

    /// <summary>...\CurrentVersion\App Paths\&lt;exe&gt; (the entry key, never the container).</summary>
    AppPathsEntry,

    /// <summary>HKLM ...\CurrentVersion\SharedDLLs (the container: the file path is the value NAME).</summary>
    SharedDlls,

    /// <summary>...\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache (the exe path is in the value NAME).</summary>
    MuiCache,

    /// <summary>HKCU ...\AppCompatFlags\Compatibility Assistant\Store (the value NAME is the path of a started exe, P-106).</summary>
    CompatibilityStore,
    CompatibilityLayers,
}

/// <summary>
/// F-031: ONE definition of where the shared values live and how a path is read from them, used by the provider (scan) and by
/// RemovalContent (re-check, FR-7), so the two cannot drift apart. Pure apart from the normalizer. Thread-safe.
/// </summary>
internal static class SharedRegistryLocations
{
    internal const string AppPathsContainer = @"Software\Microsoft\Windows\CurrentVersion\App Paths";
    internal const string SharedDllsContainer = @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs";
    internal const string MuiCacheContainer = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";

    internal const string CompatibilityStoreContainer =
        @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";

    internal const string CompatibilityLayersContainer = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private static readonly string[] LayersTail = ["Microsoft", "Windows NT", "CurrentVersion", "AppCompatFlags", "Layers"];

    private static readonly string[] MuiSuffixes = [".FriendlyAppName", ".ApplicationCompany"];
    private static readonly string[] CurrentVersion = ["Microsoft", "Windows", "CurrentVersion"];
    private static readonly string[] MuiTail = ["Classes", "Local Settings", "Software", "Microsoft", "Windows", "Shell", "MuiCache"];

    private static readonly string[] StoreTail =
        ["Microsoft", "Windows NT", "CurrentVersion", "AppCompatFlags", "Compatibility Assistant", "Store"];

    /// <summary>Classifies a PHYSICAL key (WOW6432Node spelled out, as in <see cref="RegistryPath"/>).</summary>
    public static SharedLocation Classify(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var s = key.Segments;
        if (s.Count == 0)
        {
            return SharedLocation.None;
        }

        if (Same(s, 1, MuiTail) && s.Count == 1 + MuiTail.Length)
        {
            return SharedLocation.MuiCache;
        }

        // The Store key itself, HKCU only: never a subkey, never the HKLM mirror.
        if (key.Hive == RegistryHive.CurrentUser && s.Count == 1 + StoreTail.Length && Same(s, 1, StoreTail))
        {
            return SharedLocation.CompatibilityStore;
        }

        var i = s.Count > 1 && s[1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        if (s.Count == i + LayersTail.Length && CoversCompatibilityLayers(key))
        {
            return SharedLocation.CompatibilityLayers;
        }

        if (!Same(s, i, CurrentVersion))
        {
            return SharedLocation.None;
        }

        var rest = s.Count - i - CurrentVersion.Length;
        if (rest == 2 && s[i + 3].Equals("App Paths", StringComparison.OrdinalIgnoreCase))
        {
            return SharedLocation.AppPathsEntry;
        }

        return rest == 1 && key.Hive == RegistryHive.LocalMachine && s[i + 3].Equals("SharedDLLs", StringComparison.OrdinalIgnoreCase)
            ? SharedLocation.SharedDlls
            : SharedLocation.None;
    }

    public static bool CoversCompatibilityLayers(RegistryPath key)
    {
        var s = key.Segments;
        return key.Hive is RegistryHive.CurrentUser or RegistryHive.LocalMachine && s.Count > 0
            && s[0].Equals("Software", StringComparison.OrdinalIgnoreCase)
            && Same(s, s.Count > 1 && s[1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 2 : 1, LayersTail);
    }

    /// <summary>The value "Path" of an App Paths entry (the only one besides the default value that F-031 touches).</summary>
    public static bool IsAppPathsPath(RegistryPath key, string valueName) =>
        Classify(key) == SharedLocation.AppPathsEntry && valueName.Equals("Path", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of the value without a known MuiCache suffix; null for any other name.</summary>
    public static string? MuiPathText(string valueName)
    {
        foreach (var suffix in MuiSuffixes)
        {
            if (valueName.Length > suffix.Length && valueName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return valueName[..^suffix.Length];
            }
        }

        return null;
    }

    /// <summary>The absolute path written in the value NAME (SharedDLLs, MuiCache, the Compatibility Assistant
    /// Store); null for another place, a name with '%'
    /// (never expanded, S-19), a relative path or an unknown MuiCache suffix.</summary>
    public static NormalizedPath? PathFromName(RegistryPath key, string valueName, PathNormalizer normalizer)
    {
        var location = Classify(key);
        var text = location switch
        {
            SharedLocation.SharedDlls or SharedLocation.CompatibilityStore or SharedLocation.CompatibilityLayers => valueName,
            SharedLocation.MuiCache => MuiPathText(valueName),
            _ => null,
        };
        if (text is null || text.Length == 0 || text.Contains('%', StringComparison.Ordinal))
        {
            return null;
        }

        var result = normalizer.Normalize(text, PathInputKind.Literal);
        return result.IsSuccess && (location != SharedLocation.CompatibilityLayers
            || result.Value.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ? result.Value : null;
    }

    /// <summary>The directories of an App Paths "Path" value (';'-separated, optionally quoted). Null when the value is not a
    /// string, is empty, has an unexpandable variable or any item is not an absolute path.</summary>
    public static ImmutableArray<NormalizedPath>? DirectoriesOf(RegistryValue? value, PathNormalizer normalizer)
    {
        var (text, expandable) = value switch
        {
            RegistryStringValue s => (s.Value, false),
            RegistryExpandStringValue e => (e.Value, true),
            _ => (null, false),
        };
        if (text is null || (!expandable && text.Contains('%', StringComparison.Ordinal)))
        {
            return null;
        }

        var result = new List<NormalizedPath>();
        foreach (var raw in text.Split(';'))
        {
            var item = raw.Trim();
            if (item.Length >= 2 && item[0] == '"' && item[^1] == '"')
            {
                item = item[1..^1].Trim();
            }

            if (item.Length == 0)
            {
                continue;
            }

            var path = normalizer.Normalize(item, PathInputKind.Text);
            if (!path.IsSuccess)
            {
                return null;
            }

            if (!result.Contains(path.Value))
            {
                result.Add(path.Value);
            }
        }

        return result.Count == 0 ? null : [.. result];
    }

    private static bool Same(IReadOnlyList<string> segments, int start, string[] expected)
    {
        if (segments.Count < start + expected.Length)
        {
            return false;
        }

        for (var n = 0; n < expected.Length; n++)
        {
            if (!segments[start + n].Equals(expected[n], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
