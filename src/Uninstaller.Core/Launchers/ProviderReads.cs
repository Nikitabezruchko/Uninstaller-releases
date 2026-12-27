using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Launchers;

/// <summary>Read-only helpers shared by launcher providers. Everything returned is raw data; the framework validates it again (F-068 FR-3).</summary>
internal static class ProviderReads
{
    public const string UninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public static readonly (RegistryHive Hive, RegistryView View)[] UninstallLocations =
    [
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
        (RegistryHive.CurrentUser, RegistryView.Registry64),
    ];

    public static string? ReadString(IRegistry registry, RegistryHive hive, RegistryView view, string subKey, string name, ILogger log)
    {
        try
        {
            return registry.GetValue(hive, view, subKey, name) switch
            {
                RegistryStringValue s => s.Value,
                RegistryExpandStringValue e => e.Value,
                _ => null,
            };
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Launcher: registry value {Name} of {Key} cannot be read.", name, subKey);
            return null;
        }
    }

    /// <summary>A drive-rooted folder with '\' separators and no '.'/'..' segments (S-19); null otherwise.</summary>
    public static string? CleanFolder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var path = raw.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        return path.Length > 2 && PathSyntax.IsDriveRooted(path + "\\") && path.Split('\\').All(s => s is not ("." or ".." or "")) ? path : null;
    }

    /// <summary>The first Uninstall entry (machine 64/32, user) whose DisplayName equals <paramref name="displayName"/>: its key name and InstallLocation.</summary>
    public static (string KeyName, string? InstallLocation)? FindUninstallEntry(IRegistry registry, string displayName, ILogger log)
    {
        foreach (var (hive, view) in UninstallLocations)
        {
            IReadOnlyList<string> names;
            try
            {
                names = registry.GetSubKeyNames(hive, view, UninstallRoot);
            }
            catch (SystemIoException)
            {
                continue;
            }

            foreach (var name in names)
            {
                var key = $@"{UninstallRoot}\{name}";
                if (string.Equals(ReadString(registry, hive, view, key, "DisplayName", log)?.Trim(), displayName, StringComparison.OrdinalIgnoreCase))
                {
                    return (name, CleanFolder(ReadString(registry, hive, view, key, "InstallLocation", log)));
                }
            }
        }

        return null;
    }

    /// <summary>The hive/view of the Uninstall key with this exact name (machine 64/32, user); null if there is none. An I/O error is an exception.</summary>
    public static (RegistryHive Hive, RegistryView View)? FindUninstallKey(IRegistry registry, string keyName)
    {
        foreach (var (hive, view) in UninstallLocations)
        {
            if (registry.KeyExists(hive, view, $@"{UninstallRoot}\{keyName}"))
            {
                return (hive, view);
            }
        }

        return null;
    }

    /// <summary>Every Uninstall entry (machine 64/32, user). An unreadable parent is skipped and reported by <paramref name="complete"/>.</summary>
    public static List<(RegistryHive Hive, RegistryView View, string Name)> EnumerateUninstall(IRegistry registry, ILogger log, out bool complete)
    {
        complete = true;
        var result = new List<(RegistryHive, RegistryView, string)>();
        foreach (var (hive, view) in UninstallLocations)
        {
            try
            {
                result.AddRange(registry.GetSubKeyNames(hive, view, UninstallRoot).Select(n => (hive, view, n)));
            }
            catch (SystemIoException e)
            {
                if (e.Kind != IoErrorKind.NotFound)
                {
                    complete = false;
                    log.LogWarning(e, "Launcher: the Uninstall list cannot be read.");
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Splits an uninstall command into an existing absolute <c>.exe</c> and its raw arguments (F-044 FR-2 shape: a quoted path, or the first
    /// <c>.exe</c> boundary where the file exists). No variable expansion and no current-folder lookup: such a command is refused (null). Stricter than <c>UninstallCommandParser</c> (F-044) on purpose: that one expands variables and resolves bare names; here a launcher command is run from provider data, so anything not already absolute is refused. Keep both in line with F-044 FR-2.
    /// </summary>
    public static (string Exe, string Arguments)? SplitExeCommand(IFileSystem files, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('%') || raw.Contains('\0'))
        {
            return null;
        }

        var text = raw.Trim();
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? Accept(files, text[1..end], text[(end + 1)..]) : null;
        }

        for (var end = 4; end <= text.Length; end++)
        {
            if ((end == text.Length || text[end] == ' ') && text.AsSpan(end - 4, 4).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                && Accept(files, text[..end], text[end..]) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static (string, string)? Accept(IFileSystem files, string exe, string arguments) =>
        exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && CleanFolder(exe) == exe && IsFile(files, exe) ? (exe, arguments.Trim()) : null;

    public static bool IsFile(IFileSystem files, string path) => Try(() => files.GetEntry(path) is { IsDirectory: false });

    public static bool IsDirectory(IFileSystem files, string path) => Try(() => files.GetEntry(path) is { IsDirectory: true });

    private static bool Try(Func<bool> query)
    {
        try
        {
            return query();
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return false;
        }
    }
}
