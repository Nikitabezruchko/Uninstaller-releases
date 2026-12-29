using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Scanning;

/// <summary>What a PHYSICAL registry key is within the Classes containers (F-036): decides which targets of F-036 are legal at all.</summary>
internal enum ClassesRole
{
    /// <summary>Not under a Classes container (or the container itself): F-036 has no say.</summary>
    Outside,

    /// <summary>Classes\Local Settings: other features (MuiCache, F-031).</summary>
    Exempt,

    /// <summary>Classes\&lt;ProgID or URL scheme&gt; — a direct child, not an extension and not a structural key.</summary>
    ProgId,

    /// <summary>Classes\.ext — the extension key itself.</summary>
    Extension,

    /// <summary>...\shell\&lt;verb&gt;\command of a ProgID, or SystemFileAssociations\&lt;X&gt;\shell\&lt;verb&gt;\command.</summary>
    Command,

    /// <summary>Anything else under Classes (verbs, handlers, SystemFileAssociations, CLSID...): never a target of F-036 (FR-2).</summary>
    Other,
}

/// <summary>
/// F-036: ONE definition of where file associations and protocol handlers live and how they are told apart. Used by the provider (scan),
/// RemovalContent (re-check, FR-2/FR-4) and RegistryRestore (FR-6), so they cannot drift apart. Pure apart from the registry reads of
/// <see cref="BindingsRemain"/>. Thread-safe.
/// </summary>
internal static class AssociationLocations
{
    private const string FileExts = @"\Microsoft\Windows\CurrentVersion\Explorer\FileExts";
    private const string OpenWith = "OpenWithProgids";

    /// <summary>Structural children of Classes: never a ProgID of a program.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemFileAssociations", "Applications", "CLSID", "Interface", "TypeLib", "AppID", "Local Settings", "MIME", "WOW6432Node",
        "Installer", "*", "Directory", "Folder", "Drive", "AllFilesystemObjects", "Unknown", "DirectShow", "Media Type", "MediaFoundation",
    };

    public static string ClassesKey(RegistryHive hive) => hive == RegistryHive.LocalMachine ? @"SOFTWARE\Classes" : @"Software\Classes";

    /// <summary>The containers of a scope: Classes and Classes\WOW6432Node (two versions of a registration, never mixed).</summary>
    public static string[] Containers(RegistryHive hive) => [ClassesKey(hive), ClassesKey(hive) + @"\WOW6432Node"];

    public static string FileExtsKey(RegistryHive hive) => (hive == RegistryHive.LocalMachine ? "SOFTWARE" : "Software") + FileExts;

    /// <summary>A ProgID name that can be a key directly under Classes: no path separator, not an extension, not structural.</summary>
    public static bool IsProgIdName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.Contains('\\', StringComparison.Ordinal)
        && name[0] != '.' && !Reserved.Contains(name);

    /// <summary>The number of leading segments of the Classes container the key lies in (2 or 3); 0 — not under Classes.</summary>
    private static int ContainerLength(RegistryPath key)
    {
        var s = key.Segments;
        if (s.Count < 2 || !s[1].Equals("Classes", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return s.Count > 2 && s[2].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
    }

    public static ClassesRole RoleOf(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var s = key.Segments;
        var len = ContainerLength(key);
        if (len == 0 || s.Count == len)
        {
            return ClassesRole.Outside;
        }

        var first = s[len];
        if (first.Equals("Local Settings", StringComparison.OrdinalIgnoreCase))
        {
            return ClassesRole.Exempt;
        }

        if (first.Length > 0 && first[0] == '.')
        {
            return s.Count == len + 1 ? ClassesRole.Extension : ClassesRole.Other;
        }

        if (first.Equals("SystemFileAssociations", StringComparison.OrdinalIgnoreCase))
        {
            return s.Count == len + 5 && s[len + 2].Equals("shell", StringComparison.OrdinalIgnoreCase)
                && s[len + 4].Equals("command", StringComparison.OrdinalIgnoreCase) ? ClassesRole.Command : ClassesRole.Other;
        }

        if (!IsProgIdName(first))
        {
            return ClassesRole.Other;
        }

        return s.Count == len + 1 ? ClassesRole.ProgId
            : s.Count == len + 4 && s[len + 1].Equals("shell", StringComparison.OrdinalIgnoreCase)
                && s[len + 3].Equals("command", StringComparison.OrdinalIgnoreCase) ? ClassesRole.Command : ClassesRole.Other;
    }

    /// <summary>The key is exactly "Classes\.ext" in the native or the WOW6432Node container of a hive.</summary>
    public static bool IsClassesExtension(RegistryPath key) => RoleOf(key) == ClassesRole.Extension;

    /// <summary>The key is Explorer\FileExts\.ext (the choice of the user; UserChoice inside it is protected by Windows).</summary>
    public static bool IsFileExtsExtension(RegistryPath key)
    {
        var s = key.Segments;
        var tail = FileExts.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (s.Count != 1 + tail.Length + 1 || s[^1].Length == 0 || s[^1][0] != '.')
        {
            return false;
        }

        return !tail.Where((t, i) => !s[1 + i].Equals(t, StringComparison.OrdinalIgnoreCase)).Any();
    }

    /// <summary>F-010: the ProgID name matches the program's name — an exact program name (not a one-word variant) or a whole-word
    /// token; a publisher name alone is not enough. The ownership proof is still the own command (FR-1).</summary>
    public static bool UniqueName(NameProfile name, string progId)
    {
        ArgumentNullException.ThrowIfNull(name);
        var match = name.Match(progId, NameSubject.RegistryKey);
        return match.Kind switch
        {
            NameMatchKind.ExactProgramName => !match.SingleWordVariantOnly,

            // A token of the PROGRAM's name, never one of the publisher alone (R1-2).
            NameMatchKind.Token => match.MatchedTokens.Any(t => name.ProgramTokens.Contains(t, StringComparer.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    private static readonly string[] WindowsPrefixes = ["ms-", "microsoft", "windows", "wmp.", "wab.", "shell.", "wpd", "findapp."];

    private static readonly HashSet<string> WindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "regedit", "WdMam", "MSStorageSense", "imesxfile", "IMEDictionaryCompiler", "search-ms", "htmlfile", "regfile", "mscfile",
        "InternetShortcut", "VBSFile", "JSFile", "WSFFile", "CABFolder", "CLSID", "AppX", "Windows.Photos", "Drive", "Folder",
    };

    /// <summary>F-036 FR-2: a ProgID of Windows (by name) is never a tree of a program, whatever its command says (S2-1).</summary>
    public static bool IsWindowsProgId(string name) =>
        WindowsNames.Contains(name) || WindowsPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>S2-1: the name matches (exact name or a token, publisher included) ANOTHER installed program вЂ” the ProgID is probably its.</summary>
    public static bool NamesAnotherProgram(ForeignInstallIndex index, RemovalTarget target, string progId) =>
        index.Foreign.Any(p => p.Id != target.Program && p.Name.Match(progId, NameSubject.RegistryKey).Kind != NameMatchKind.None)
        || index.Targets.All.Any(t => t != target && t.Anchors.Name.Match(progId, NameSubject.RegistryKey).Kind != NameMatchKind.None);

    /// <summary>The name allows a TREE: unique to the program (F-010), not a Windows ProgID, not the name of another installed program.</summary>
    public static bool TreeName(ForeignInstallIndex index, RemovalTarget target, string progId) =>
        UniqueName(target.Anchors.Name, progId) && !IsWindowsProgId(progId) && !NamesAnotherProgram(index, target, progId);
    /// <summary>Keys of the item data of a reset: the original owner's exe or Full root (F-036 FR-6).</summary>
    public const string OwnerExeKey = "ownerExe";

    public const string OwnerRootKey = "ownerRoot";

    /// <summary>F-036 FR-3a: the reset was of an extension whose ProgID the native uninstaller had already removed.</summary>
    public const string RemovedProgIdKey = "removedProgId";

    /// <summary>F-036 FR-3a: no key of that name in any scope or container. Reads may throw — the caller then refuses.</summary>
    public static bool ProgIdGone(IRegistry registry, string progId) =>
        new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine }
            .SelectMany(hive => Containers(hive).Select(container => (hive, container)))
            .All(c => registry.GetKeyInfo(c.hive, RegistryView.Registry64, $@"{c.container}\{progId}") is null);

    private static readonly string[] ProgIdValues = ["", "URL Protocol", "EditFlags", "FriendlyAppName", "Application"];

    /// <summary>
    /// FR-2 (S-1 of the safety review): the WHOLE content of the ProgID tree is known and harmless — otherwise it is not a tree of the
    /// program (a Windows ProgID with a replaced command, a COM handler, a delegate). Allowed: values "", URL Protocol, EditFlags,
    /// FriendlyAppName, Application; subkeys shell (value "" only; verbs with MUIVerb/Icon and ONE subkey command with the value ""
    /// only), DefaultIcon (an own path or none), CurVer (an own ProgID). Anything else — shellex, CLSID, DelegateExecute, DropTarget,
    /// a link, an unreadable key — is "not ours". Reads may throw.
    /// </summary>
    public static bool OwnContent(IRegistry registry, PathNormalizer normalizer, ForeignInstallIndex index, RemovalTarget target, RegistryHive hive, string progIdKey)
    {
        const RegistryView v = RegistryView.Registry64;
        if (!OnlyValues(registry, hive, progIdKey, ProgIdValues))
        {
            return false;
        }

        foreach (var sub in registry.GetSubKeyNames(hive, v, progIdKey))
        {
            var key = $@"{progIdKey}\{sub}";
            if (registry.GetKeyInfo(hive, v, key) is not { IsLink: false })
            {
                return false;
            }

            if (sub.Equals("DefaultIcon", StringComparison.OrdinalIgnoreCase))
            {
                if (!OnlyValues(registry, hive, key, [""]) || registry.GetSubKeyNames(hive, v, key).Count != 0
                    || !IconIsOwn(registry.GetValue(hive, v, key, string.Empty), normalizer, index, target))
                {
                    return false;
                }
            }
            else if (sub.Equals("CurVer", StringComparison.OrdinalIgnoreCase))
            {
                if (!OnlyValues(registry, hive, key, [""]) || registry.GetSubKeyNames(hive, v, key).Count != 0
                    || registry.GetValue(hive, v, key, string.Empty) is not RegistryStringValue { Value: { } cur } || !UniqueName(target.Anchors.Name, cur.Trim()))
                {
                    return false;
                }
            }
            else if (sub.Equals("shell", StringComparison.OrdinalIgnoreCase))
            {
                if (!OnlyValues(registry, hive, key, [""]) || !OwnVerbs(registry, normalizer, index, target, hive, key))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// BUG-036-05: a URL scheme with no command of its own ("audacity") — URL Protocol and the ONE subkey CurVer — names its versioned
    /// ProgID. Returns that name, or null for any other shape. The name proves nothing by itself: the caller still needs the own
    /// ProgID behind it, <see cref="TreeName"/> and <see cref="OwnContent"/> of the scheme key. Reads may throw.
    /// </summary>
    public static string? AliasedProgId(IRegistry registry, RegistryHive hive, string key)
    {
        const RegistryView v = RegistryView.Registry64;
        return registry.GetSubKeyNames(hive, v, key) is [var only] && only.Equals("CurVer", StringComparison.OrdinalIgnoreCase)
            && registry.GetValueNames(hive, v, key).Contains("URL Protocol", StringComparer.OrdinalIgnoreCase)
            && registry.GetValue(hive, v, $@"{key}\CurVer", string.Empty) is RegistryStringValue { Value: { } text }
            && IsProgIdName(text.Trim())
                ? text.Trim()
                : null;
    }

    private static bool OwnVerbs(IRegistry registry, PathNormalizer normalizer, ForeignInstallIndex index, RemovalTarget target, RegistryHive hive, string shell)
    {
        foreach (var verb in registry.GetSubKeyNames(hive, RegistryView.Registry64, shell))
        {
            var key = $@"{shell}\{verb}";
            var subs = registry.GetSubKeyNames(hive, RegistryView.Registry64, key);
            if (registry.GetKeyInfo(hive, RegistryView.Registry64, key) is not { IsLink: false } || subs.Count != 1
                || !subs[0].Equals("command", StringComparison.OrdinalIgnoreCase) || !OnlyValues(registry, hive, key, ["", "MUIVerb", "Icon"])
                || !IconIsOwn(registry.GetValue(hive, RegistryView.Registry64, key, "Icon"), normalizer, index, target)
                || registry.GetKeyInfo(hive, RegistryView.Registry64, $@"{key}\command") is not { IsLink: false }
                || registry.GetSubKeyNames(hive, RegistryView.Registry64, $@"{key}\command").Count != 0
                || !OnlyValues(registry, hive, $@"{key}\command", [""]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool OnlyValues(IRegistry registry, RegistryHive hive, string key, string[] allowed) =>
        registry.GetValueNames(hive, RegistryView.Registry64, key).All(n => allowed.Contains(n, StringComparer.OrdinalIgnoreCase));

    /// <summary>An icon value: absent, text without a path (a resource name, an index) or a path that binds to the program.</summary>
    private static bool IconIsOwn(RegistryValue? value, PathNormalizer normalizer, ForeignInstallIndex index, RemovalTarget target)
    {
        if (value is null)
        {
            return true;
        }

        if (value is not (RegistryStringValue or RegistryExpandStringValue))
        {
            return false;
        }

        var text = (value is RegistryStringValue s ? s.Value : ((RegistryExpandStringValue)value).Value).Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            text = close < 0 ? text[1..] : text[1..close];
        }
        else if (text.LastIndexOf(',') is > 0 and var comma && int.TryParse(text[(comma + 1)..], out _))
        {
            text = text[..comma];
        }

        if (!text.Contains('\\', StringComparison.Ordinal) && !text.Contains('/', StringComparison.Ordinal) && !text.Contains('%', StringComparison.Ordinal))
        {
            return text.Length == 0 || !text.Contains(':', StringComparison.Ordinal);
        }

        return normalizer.Normalize(text, PathInputKind.Text) is { IsSuccess: true } ok && ShortcutBinding.Binds(index, target, ok.Value);
    }

    /// <summary>
    /// FR-2 (first sentence): a ProgID goes as a tree only if EVERY verb of it is the program's own — each <c>shell\&lt;verb&gt;\command</c>
    /// default value is a direct command (ONE exe) that binds to the target. A verb without a readable own command (a foreign or unknown
    /// handler) makes the whole tree not offered. Returns the exe and argument paths of all verbs (for S-06), or null; reads may throw.
    /// </summary>
    public static List<NormalizedPath>? OwnVerbPaths(IRegistry registry, IFileSystem files, PathNormalizer normalizer, ForeignInstallIndex index, RemovalTarget target,
        RegistryHive hive, string progIdKey)
    {
        var verbs = SubKeys(registry, hive, $@"{progIdKey}\shell");
        if (verbs.Count == 0)
        {
            return null;
        }

        var paths = new List<NormalizedPath>();
        foreach (var verb in verbs)
        {
            var raw = registry.GetValue(hive, RegistryView.Registry64, $@"{progIdKey}\shell\{verb}\command", string.Empty);
            if (StartupLocations.ParseCommand(raw, normalizer, files)?.Exe is not { } exe || !ShortcutBinding.Binds(index, target, exe))
            {
                return null;
            }

            paths.AddRange([exe, .. StartupLocations.ArgumentPathsOf(raw, normalizer, files)]);
        }

        return paths;
    }

    /// <summary>FR-6 (restore side): a quarantined item is the default value of a Classes extension key — only a reset puts it there.</summary>
    public static bool IsResetItem(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Kind == QuarantineItemKind.RegistryValue && item.ValueName is { Length: 0 }
            && RegistryItemData.TryDecode(item.Data) is { } info
            && IsClassesExtension(new RegistryPath(info.Hive, info.PhysicalSubKey, RegistryView.Registry64, info.PhysicalSubKey));
    }

    /// <summary>
    /// FR-4: does ANY file extension still point to the ProgID — the default value of a Classes extension (both scopes, both containers),
    /// a value of its OpenWithProgids, the UserChoice of Explorer\FileExts. Incomplete reading is "yes" (the ProgID stays protected).
    /// </summary>
    public static bool BindingsRemain(IRegistry registry, string progId)
    {
        try
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (var container in Containers(hive))
                {
                    foreach (var name in SubKeys(registry, hive, container))
                    {
                        if (name.Length > 0 && name[0] == '.'
                            && Points(registry.GetValue(hive, RegistryView.Registry64, $@"{container}\{name}", string.Empty), progId))
                        {
                            return true;
                        }
                    }
                }

                if (OpenWithLists(registry, hive).Any(list => WithProgId(registry, hive, list, progId)))
                {
                    return true;
                }

                var exts = FileExtsKey(hive);
                foreach (var name in SubKeys(registry, hive, exts))
                {
                    if (Points(registry.GetValue(hive, RegistryView.Registry64, $@"{exts}\{name}\UserChoice", "ProgId"), progId))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (SystemIoException)
        {
            return true;
        }
    }

    /// <summary>P-93: every "OpenWithProgids" list of a hive, existing or not — of an extension in both Classes containers and in
    /// Explorer\FileExts. ONE enumeration for the search and for <see cref="BindingsRemain"/>. Reads may throw.</summary>
    public static IEnumerable<string> OpenWithLists(IRegistry registry, RegistryHive hive) =>
        Containers(hive).SelectMany(container => SubKeys(registry, hive, container).Where(n => n.Length > 0 && n[0] == '.')
                .Select(n => $@"{container}\{n}\{OpenWith}"))
            .Concat(SubKeys(registry, hive, FileExtsKey(hive)).Select(n => $@"{FileExtsKey(hive)}\{n}\{OpenWith}"));

    /// <summary>The key is the "OpenWithProgids" list of an extension in one of the places of <see cref="OpenWithLists"/>.</summary>
    public static bool IsOpenWithList(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Name.Equals(OpenWith, StringComparison.OrdinalIgnoreCase) && key.Parent is { } extension
            && extension.Name.Length > 0 && extension.Name[0] == '.' && (IsClassesExtension(extension) || IsFileExtsExtension(extension));
    }

    private static bool Points(RegistryValue? value, string progId) =>
        value is RegistryStringValue { Value: { } text } && text.Trim().Equals(progId, StringComparison.OrdinalIgnoreCase);

    private static bool WithProgId(IRegistry registry, RegistryHive hive, string subKey, string progId)
    {
        try
        {
            return registry.GetValueNames(hive, RegistryView.Registry64, subKey).Any(n => n.Equals(progId, StringComparison.OrdinalIgnoreCase));
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> SubKeys(IRegistry registry, RegistryHive hive, string subKey)
    {
        try
        {
            return registry.GetSubKeyNames(hive, RegistryView.Registry64, subKey);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return [];
        }
    }
}
