using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Safety;

/// <summary>One SharedDLLs value: where it was found and what it held when the snapshot was taken.</summary>
internal sealed record SharedDllEntry(RegistryView View, string ValueName, RegistryValue? Value);

/// <summary>
/// S-09 data of one run (F-029 FR-7, ADR-010 p.5 ed. 2), built once per <see cref="SafetyContext"/>: SharedDLLs (both views) and the
/// clients of Windows Installer components by key path. Read-only: only GetSubKeyNames/GetValueNames/GetValue. Immutable after build.
/// </summary>
internal sealed class SharedFileData
{
    internal const string SharedDllsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
    internal const string UserDataKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";

    private SharedFileData(
        Dictionary<NormalizedPath, List<SharedDllEntry>> sharedDlls,
        Dictionary<NormalizedPath, HashSet<string>> msiClients,
        bool msiAvailable)
    {
        SharedDlls = sharedDlls;
        MsiClients = msiClients;
        MsiAvailable = msiAvailable;
    }

    public IReadOnlyDictionary<NormalizedPath, List<SharedDllEntry>> SharedDlls { get; }

    /// <summary>Key path of a file component → client ProductCodes ("{GUID}" upper case).</summary>
    public IReadOnlyDictionary<NormalizedPath, HashSet<string>> MsiClients { get; }

    /// <summary>False when the Windows Installer data could not be read: only SharedDLLs is checked (AC-16).</summary>
    public bool MsiAvailable { get; }

    /// <exception cref="SystemIoException">SharedDLLs exists but cannot be read — the rule fails closed (CheckFailed).</exception>
    public static SharedFileData Build(IRegistry registry, PathNormalizer normalizer, ILogger log)
    {
        var sharedDlls = new Dictionary<NormalizedPath, List<SharedDllEntry>>();
        foreach (var view in (ReadOnlySpan<RegistryView>)[RegistryView.Registry64, RegistryView.Registry32])
        {
            IReadOnlyList<string> names;
            try
            {
                names = registry.GetValueNames(RegistryHive.LocalMachine, view, SharedDllsKey);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                continue;
            }

            foreach (var name in names)
            {
                var path = normalizer.Normalize(name, PathInputKind.Literal);
                if (!path.IsSuccess)
                {
                    log.LogInformation("S-09: SharedDLLs value '{Name}' [{View}] is not a path ({Reason}); ignored.", name, view, path.Reason);
                    continue;
                }

                var value = registry.GetValue(RegistryHive.LocalMachine, view, SharedDllsKey, name);
                if (!sharedDlls.TryGetValue(path.Value, out var list))
                {
                    sharedDlls[path.Value] = list = [];
                }

                list.Add(new SharedDllEntry(view, name, value));
            }
        }

        var clients = new Dictionary<NormalizedPath, HashSet<string>>();
        var available = true;
        try
        {
            ReadComponents(registry, normalizer, clients);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "S-09: Windows Installer data is unavailable ({Kind}); only SharedDLLs is checked.", e.Kind);
            clients.Clear();
            available = false;
        }

        return new SharedFileData(sharedDlls, clients, available);
    }

    private static void ReadComponents(IRegistry registry, PathNormalizer normalizer, Dictionary<NormalizedPath, HashSet<string>> clients)
    {
        IReadOnlyList<string> users;
        try
        {
            users = registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, UserDataKey);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return;
        }

        foreach (var user in users)
        {
            var componentsKey = $@"{UserDataKey}\{user}\Components";
            IReadOnlyList<string> components;
            try
            {
                components = registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, componentsKey);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                continue;
            }

            foreach (var component in components)
            {
                var key = $@"{componentsKey}\{component}";
                IReadOnlyList<string> products;
                try
                {
                    products = registry.GetValueNames(RegistryHive.LocalMachine, RegistryView.Registry64, key);
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
                {
                    continue; // vanished meanwhile
                }

                foreach (var packed in products)
                {
                    if (PackedGuid.Unpack(packed) is not { } product
                        || registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, packed) is not RegistryStringValue { Value: var data }
                        || !IsFilePath(data))
                    {
                        continue; // registry key paths ("01:\…"), absent components ("C?\…"), foreign data
                    }

                    var path = normalizer.Normalize(data, PathInputKind.Literal);
                    if (!path.IsSuccess)
                    {
                        continue;
                    }

                    if (!clients.TryGetValue(path.Value, out var set))
                    {
                        clients[path.Value] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    // The packed all-zero client is a permanent component: it never matches a target, so it stays foreign.
                    set.Add(product);
                }
            }
        }
    }

    private static bool IsFilePath(string data) => data.Length >= 3 && char.IsAsciiLetter(data[0]) && data[1] == ':' && data[2] == '\\';
}
