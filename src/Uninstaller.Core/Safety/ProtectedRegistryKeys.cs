using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Safety;

/// <summary>
/// The data of S-04 (F-008 FR-15 – FR-17, NFR-2) and its matching. Works on the PHYSICAL form of <see cref="RegistryPath"/> only,
/// so both views of one key are judged the same (F-007 FR-19). Pure, thread-safe.
/// </summary>
internal static class ProtectedRegistryKeys
{
    /// <summary>Pattern segment matching any one segment.</summary>
    private const string Any = "\0any";

    private const string CurrentVersion = "CurrentVersion";

    /// <summary>FR-15: the only subtrees where keys and values may be targets (first physical segment, per hive).</summary>
    private static readonly Dictionary<RegistryHive, string> AllowedRoot = new()
    {
        [RegistryHive.LocalMachine] = "SOFTWARE",
        [RegistryHive.CurrentUser] = "Software",
    };

    /// <summary>Roots R of FR-16 below the allowed root: R itself and R\WOW6432Node.</summary>
    private static readonly string[][] RootsBelowAllowed = [[], ["WOW6432Node"]];

    /// <summary>FR-16, relative to each R. Self and ancestors are protected.</summary>
    private static readonly string[][] UnderRoot =
    [
        [],
        ["WOW6432Node"],
        ["Microsoft"],
        ["Microsoft", "Windows"],
        ["Microsoft", "Windows NT"],
        ["Policies"],
        ["Policies", "Microsoft"],
        ["Policies", "Microsoft", Any],
        ["Classes"],
        ["Microsoft", "Windows", CurrentVersion],
        ["Microsoft", "Windows", CurrentVersion, Any],
        ["Microsoft", "Windows", CurrentVersion, Any, Any],
        ["Microsoft", "Windows", CurrentVersion, "Explorer", "StartupApproved", Any],
        ["Microsoft", "Windows", CurrentVersion, "Installer", "UserData", Any, Any],
        ["Microsoft", "Windows NT", CurrentVersion, "AppCompatFlags", "Compatibility Assistant", "Store"],
        ["Microsoft", "Windows NT", CurrentVersion],
        ["Microsoft", "Windows NT", CurrentVersion, Any],
        ["Microsoft", "Windows NT", CurrentVersion, Any, Any],

        // Registrations shared by all programs: an own entry below them is allowed, the list itself never goes. "ODBC" is also a word of
        // the name of every ODBC driver (S-07), so the search by name does propose it.
        ["Clients", Any],
        ["ODBC", Any],
        ["ODBC", Any, "ODBC Drivers"],
        ["ODBC", Any, "ODBC Core"],
        ["ODBC", Any, "ODBC Data Sources"],
        ["Khronos", Any, Any],
        ["RegisteredApplications"],
        ["OpenSSH"],
        .. new[]
        {
            ".NETFramework", "NET Framework Setup", "Active Setup", "COM3", "Cryptography", "CTF", "EnterpriseCertificates", "Fusion", "IdentityCRL",
            "Input", "Internet Explorer", "Ole", "PolicyManager", "Rpc", "Shared Tools", "SystemCertificates", "WBEM", "Windows Defender",
            "Windows Script Host", "Windows Search", "Windows Security Health", "WindowsRuntime",
        }.Select(name => (string[])["Microsoft", name]),
    ];

    /// <summary>Entries of these keys below CurrentVersion are allowed (…\Uninstall\Discord, …\App Paths\discord.exe).</summary>
    private static readonly string[] CurrentVersionListKeys = ["Uninstall", "App Paths"];

    /// <summary>Classes containers C = R\Classes and R\Classes\WOW6432Node.</summary>
    private static readonly string[][] ClassesContainers = [["Classes"], ["Classes", "WOW6432Node"]];

    /// <summary>FR-16 under each C ("*" here is the literal key named "*"; <see cref="Any"/> is any one segment).</summary>
    private static readonly string[][] UnderClasses =
    [
        ["Installer", Any], ["http"], ["https"], ["ftp"], ["mailto"], ["file"],
        ["exefile"], ["lnkfile"], ["batfile"], ["cmdfile"], ["txtfile"], ["Unknown"],
        ["Directory", "Background", "shell"], ["Directory", "Background", "shellex", "ContextMenuHandlers"],
        ["CLSID"], ["Interface"], ["TypeLib"], ["AppID"], ["*"], ["Directory"], ["Folder"], ["Drive"], ["AllFilesystemObjects"],
        ["SystemFileAssociations"], ["Applications"], ["MIME"], ["MIME", "Database"], ["Local Settings"], ["WOW6432Node"],

        // SystemFileAssociations\<X> (.txt, image, ...), every key directly under <X> (shell, shellex, OpenWithList, ...) and every
        // key directly under <X>\shellex (ContextMenuHandlers, ...). Verbs and handlers of programs below them are allowed (S-16).
        ["SystemFileAssociations", Any, Any],
        ["SystemFileAssociations", Any, "shellex", Any],
    ];

    /// <summary>Additional roots L (FR-16) below each C: the mirror of the Software root (MuiCache, Bags, AppContainer data).</summary>
    private static readonly string[] LocalSettingsRoot = ["Local Settings", "Software"];

    /// <summary>FR-16 under each L. Self and ancestors are protected; no Uninstall/App Paths exception here.</summary>
    private static readonly string[][] UnderLocalSettings =
    [
        ["Microsoft", "Windows", CurrentVersion, Any, Any],
        ["Microsoft", "Windows NT", CurrentVersion, Any, Any],
        ["Microsoft", "Windows", "Shell", "MuiCache"],
        ["Microsoft", "Windows", "Shell", "Bags"],
        ["Microsoft", "Windows", "Shell", "BagMRU"],
    ];

    /// <summary>FR-17: parents of extension keys, anywhere in the path.</summary>
    private static readonly string[][] ExtensionParents =
        [["Classes"], ["Classes", "Wow6432Node"], ["Explorer", "FileExts"], ["OpenWith", "FileExts"]];

    /// <summary>
    /// FR-19: parents under which an association reset is allowed — Classes and Explorer\FileExts only. OpenWith\FileExts is an
    /// extension parent for FR-17 (its keys are never deleted) but no reset is defined for it (BUG-M1-02).
    /// </summary>
    private static readonly string[][] ResetParents = [["Classes"], ["Classes", "Wow6432Node"], ["Explorer", "FileExts"]];

    /// <summary>All FR-16 patterns, relative to the allowed root of a hive.</summary>
    private static readonly string[][] Protected = BuildProtected();

    /// <summary>FR-15: inside HKLM\SOFTWARE or HKCU\Software (the root key itself included).</summary>
    public static bool IsInAllowedSubtrees(RegistryPath key) =>
        key.Segments.Count > 0 && key.Segments[0].Equals(AllowedRoot[key.Hive], StringComparison.OrdinalIgnoreCase);

    /// <summary>FR-16: a hive root, a protected key or an ancestor of one.</summary>
    public static bool IsProtectedKey(RegistryPath key)
    {
        if (key.IsHiveRoot)
        {
            return true;
        }

        if (!IsInAllowedSubtrees(key))
        {
            return false;
        }

        if (SharedRegistryLocations.CoversCompatibilityLayers(key))
        {
            return true;
        }

        var below = key.Segments.Skip(1).ToArray();
        foreach (var pattern in Protected)
        {
            if (below.Length < pattern.Length && Matches(below, pattern, below.Length))
            {
                return true;
            }

            if (below.Length == pattern.Length && Matches(below, pattern, below.Length) && !IsListEntry(below))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>FR-17: index of the extension segment (".txt") directly under a parent of FR-17, or -1.</summary>
    public static int ExtensionSegmentIndex(RegistryPath key)
    {
        var segments = key.Segments;
        for (var i = 1; i < segments.Count; i++)
        {
            if (segments[i].StartsWith('.') && ExtensionParents.Any(parent => EndsAt(segments, i, parent)))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The key is an extension key itself (not a subkey of one).</summary>
    public static bool IsExtensionKeyItself(RegistryPath key) =>
        key.Segments.Count > 0 && ExtensionSegmentIndex(key) == key.Segments.Count - 1;

    /// <summary>FR-19: an extension key itself, directly under a parent of <see cref="ResetParents"/>.</summary>
    public static bool IsResettableExtensionKey(RegistryPath key)
    {
        var segments = key.Segments;
        var last = segments.Count - 1;
        return IsExtensionKeyItself(key) && ResetParents.Any(parent => EndsAt(segments, last, parent));
    }

    private static bool IsListEntry(string[] below)
    {
        // R\Microsoft\Windows[ NT]\CurrentVersion\{Uninstall|App Paths}\X, with R = "" or "WOW6432Node".
        var offset = below.Length > 0 && below[0].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) && below.Length == 6 ? 1 : 0;
        return below.Length == offset + 5
            && below[offset + 2].Equals(CurrentVersion, StringComparison.OrdinalIgnoreCase)
            && CurrentVersionListKeys.Any(k => below[offset + 3].Equals(k, StringComparison.OrdinalIgnoreCase));
    }

    private static bool EndsAt(IReadOnlyList<string> segments, int childIndex, string[] parent)
    {
        var start = childIndex - parent.Length;
        if (start < 0)
        {
            return false;
        }

        for (var j = 0; j < parent.Length; j++)
        {
            if (!segments[start + j].Equals(parent[j], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(string[] segments, string[] pattern, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!ReferenceEquals(pattern[i], Any) && !segments[i].Equals(pattern[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string[][] BuildProtected()
    {
        var result = new List<string[]>();
        foreach (var root in RootsBelowAllowed)
        {
            result.AddRange(UnderRoot.Select(p => (string[])[.. root, .. p]));
            foreach (var container in ClassesContainers)
            {
                foreach (var shared in new[] { "Directory", "Folder", "Drive", "*", "AllFilesystemObjects" })
                {
                    result.Add([.. root, .. container, shared, "shell"]);
                    result.Add([.. root, .. container, shared, "shellex", "ContextMenuHandlers"]);
                }

                result.AddRange(UnderClasses.Select(p => (string[])[.. root, .. container, .. p]));
                result.AddRange(UnderLocalSettings.Select(p => (string[])[.. root, .. container, .. LocalSettingsRoot, .. p]));
            }
        }

        return [.. result];
    }
}
