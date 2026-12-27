using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Ea;

/// <summary>
/// F-065 (EA app): a provider of F-068. Read-only. A game is an EA record in the machine registry whose install folder holds
/// <c>__Installer\installerdata.xml</c> (without it the folder is not taken as EA's). The game's own uninstaller (its Uninstall entry, found by
/// EQUAL install folder, never by name) does the removal through F-044; the EA app is never started.
/// </summary>
public sealed class EaProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<EaProvider> log) : ILauncherProvider
{
    public const string LauncherId = "ea";

    private static readonly string[] GameParents = [@"SOFTWARE\EA Games", @"SOFTWARE\Electronic Arts\EA Games"];
    private static readonly string[] LauncherNames = ["EA app", "EA Desktop"];
    private static readonly string[] FolderValues = ["Install Dir", "InstallDir"];
    private static readonly RegistryView[] Views = [RegistryView.Registry32, RegistryView.Registry64];
    private const string InstallerData = @"\__Installer\installerdata.xml";

    private readonly object _scanGate = new();
    private volatile IReadOnlyDictionary<string, (RegistryView View, string Key)> _records = new Dictionary<string, (RegistryView, string)>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate
    private readonly List<string> _protected = []; // under _scanGate: folders of EA records that are not confirmed games (S-05)

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots => DataFolder() is { } data ? [data] : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>The EA record of the game. An id the last scan did not see is absent only after a complete scan; an error = "present".</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return _records.TryGetValue(gameId, out var record)
            ? registry.KeyExists(RegistryHive.LocalMachine, record.View, record.Key)
            : !_lastScanComplete;
    }, ct);

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\EA Desktop" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        _protected.Clear();
        var (folder, exe, keyName) = FindLauncher();
        var uninstall = ProviderReads.EnumerateUninstall(registry, log, out var uninstallComplete);
        _scanIncomplete |= !uninstallComplete;
        var records = new Dictionary<string, (RegistryView, string)>(StringComparer.Ordinal);
        var games = ReadGames(IndexByRoot(uninstall), records, ct);
        _records = records;
        _lastScanComplete = !_scanIncomplete;
        if (exe is null && games.Count == 0 && _protected.Count == 0)
        {
            return LauncherScan.NotFound;
        }

        var data = DataFolder();
        return new LauncherScan(true, exe, keyName, folder, data is null && _protected.Count == 0 ? null : [.. (data is null ? [] : new[] { data }), .. _protected], null, games, LauncherId);
    }

    /// <summary>FR-5: the app path in the registry, or the Uninstall entry of the app; the exe must exist.</summary>
    private (string? Folder, string? Exe, string? KeyName) FindLauncher()
    {
        string? keyName = null;
        var candidates = new List<string>();
        foreach (var view in Views)
        {
            if (ProviderReads.ReadString(registry, RegistryHive.LocalMachine, view, @"SOFTWARE\Electronic Arts\EA Desktop", "DesktopAppPath", log) is { } path
                && ProviderReads.CleanFolder(path) is { } clean)
            {
                candidates.Add(clean);
            }
        }

        foreach (var name in LauncherNames)
        {
            if (ProviderReads.FindUninstallEntry(registry, name, log) is { } entry)
            {
                keyName ??= entry.KeyName;
                if (entry.InstallLocation is { } location)
                {
                    candidates.Add(location + @"\EADesktop.exe");
                    candidates.Add(location + @"\EA Desktop\EADesktop.exe");
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && ProviderReads.IsFile(files, candidate))
            {
                return (candidate[..candidate.LastIndexOf('\\')], candidate, keyName);
            }
        }

        return (null, null, keyName);
    }

    private List<LauncherGame> ReadGames(Dictionary<string, string?> byRoot, Dictionary<string, (RegistryView, string)> records, CancellationToken ct)
    {
        var result = new List<LauncherGame>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in Views)
        {
            foreach (var parent in GameParents)
            {
                foreach (var name in SubKeys(view, parent))
                {
                    ct.ThrowIfCancellationRequested();
                    var key = $@"{parent}\{name}";
                    var folder = FolderValues.Select(v => ProviderReads.CleanFolder(ProviderReads.ReadString(registry, RegistryHive.LocalMachine, view, key, v, log)))
                        .FirstOrDefault(f => f is not null);
                    if (folder is null)
                    {
                        continue;
                    }

                    if (!Confirmed(folder))
                    {
                        // FR-6: not a game. S1-2: but EA wrote this folder, so it stays protected as a foreign root of the launcher (S-05).
                        _protected.Add(folder);
                        continue;
                    }

                    if (!seenFolders.Add(folder))
                    {
                        continue; // the same game seen through the other registry view
                    }

                    var id = IdOf(view, key);
                    records[id] = (view, key);
                    result.Add(new LauncherGame(id, name.Trim(), InstallFolder: folder, FolderIsOwn: true, UninstallKeyName: MergeKey(byRoot, folder),
                        Removal: new LauncherRemoval(LauncherRemovalKind.NativeUninstaller)));
                }
            }
        }

        return result;
    }

    private IReadOnlyList<string> SubKeys(RegistryView view, string parent)
    {
        try
        {
            return registry.GetSubKeyNames(RegistryHive.LocalMachine, view, parent);
        }
        catch (SystemIoException e)
        {
            if (e.Kind != IoErrorKind.NotFound)
            {
                _scanIncomplete = true;
                log.LogWarning(e, "EA: the list of games cannot be read.");
            }

            return [];
        }
    }

    /// <summary>FR-7: the Uninstall entry whose root (InstallLocation) EQUALS the game folder; ambiguity or no match = no key.</summary>
    private static string? MergeKey(Dictionary<string, string?> byRoot, string folder) => byRoot.GetValueOrDefault(folder);

    /// <summary>One pass over the Uninstall entries per scan: root folder → key name; a root shared by two entries → null (ambiguous, no key).</summary>
    private Dictionary<string, string?> IndexByRoot(List<(RegistryHive Hive, RegistryView View, string Name)> uninstall)
    {
        var byRoot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view, name) in uninstall)
        {
            var root = ProviderReads.CleanFolder(ProviderReads.ReadString(registry, hive, view, $@"{ProviderReads.UninstallRoot}\{name}", "InstallLocation", log));
            if (root is null)
            {
                continue;
            }

            byRoot[root] = byRoot.TryGetValue(root, out var other) && other != name ? null : name;
        }

        return byRoot;
    }

    /// <summary>FR-6: <c>__Installer\installerdata.xml</c> exists. An I/O error is not "no file": the scan is incomplete and the folder is protected.</summary>
    private bool Confirmed(string folder)
    {
        try
        {
            return files.GetEntry(folder + InstallerData) is { IsDirectory: false };
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "EA: the confirming file of '{Folder}' cannot be checked; the folder is protected, not shown.", folder);
            return false;
        }
    }

    /// <summary>A stable id of the record (key names have spaces; ids are [A-Za-z0-9_.-]).</summary>
    private static string IdOf(RegistryView view, string key) =>
        "ea" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{view}|{key.ToLowerInvariant()}")))[..12].ToLowerInvariant();
}
