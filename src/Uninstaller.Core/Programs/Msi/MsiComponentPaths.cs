using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Msi;

/// <summary>One key path of a Windows Installer component. <paramref name="IsShared"/>: several products use the component, or Windows
/// Installer marked the file as shared. Path — a file, or a folder when it ends with '\'.</summary>
internal readonly record struct MsiComponentPath(string ProductCode, string Path, bool IsShared);

/// <summary>
/// Where every product of Windows Installer keeps its files: HKLM\...\Installer\UserData\&lt;SID&gt;\Components\&lt;component&gt; (64-bit view), a
/// value per product (packed ProductCode) with the key path. All users. Registry key paths ("02:\...") are left out. Read-only.
/// </summary>
internal static class MsiComponentPaths
{
    internal const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";

    /// <exception cref="SystemIoException">Anything but a key that is missing: an incomplete list must not be used.</exception>
    public static IReadOnlyList<MsiComponentPath> Read(IRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var result = new List<MsiComponentPath>();
        foreach (var sid in SubKeys(registry, Root))
        {
            var components = $@"{Root}\{sid}\Components";
            foreach (var component in SubKeys(registry, components))
            {
                ReadComponent(registry, $@"{components}\{component}", result);
            }
        }

        return result;
    }

    private static void ReadComponent(IRegistry registry, string key, List<MsiComponentPath> into)
    {
        IReadOnlyList<string> names;
        try
        {
            names = registry.GetValueNames(RegistryHive.LocalMachine, RegistryView.Registry64, key);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return; // vanished meanwhile
        }

        var clients = names.Where(n => n.Length > 0).ToList();
        foreach (var client in clients)
        {
            // Not a product (a permanent component has a client of zeros): still somebody's file.
            var product = PackedGuid.Unpack(client) ?? client;
            var paths = registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, client) switch
            {
                RegistryStringValue s => [s.Value],
                RegistryExpandStringValue s => [s.Value],
                RegistryMultiStringValue m => m.Values,
                _ => (IReadOnlyList<string>)[],
            };
            foreach (var raw in paths)
            {
                if (FilePath(raw) is { } path)
                {
                    into.Add(new MsiComponentPath(product, path, clients.Count > 1 || raw.Contains('?', StringComparison.Ordinal)));
                }
            }
        }
    }

    /// <summary>"C:\a.dll"; also "C?\a.dll" and "C:\?a.dll", the marks of a shared file. null: a registry key or not a local path.</summary>
    private static string? FilePath(string raw)
    {
        if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] is not (':' or '?') || raw[2] != '\\')
        {
            return null;
        }

        return raw.Contains('?', StringComparison.Ordinal) ? raw[0] + ":" + raw[2..].Replace("?", "", StringComparison.Ordinal) : raw;
    }

    private static IReadOnlyList<string> SubKeys(IRegistry registry, string key)
    {
        try
        {
            return registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, key);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return [];
        }
    }
}
