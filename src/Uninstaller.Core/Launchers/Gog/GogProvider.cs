using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Gog;

/// <summary>
/// F-064 (GOG): GOG Galaxy as a provider of F-068. Read-only. Games are the records of the GOG registry key (32-bit view); each game has its
/// own Inno Setup uninstaller (Uninstall key <c>&lt;id&gt;_is1</c>), so removal is the native uninstaller (F-044) and Galaxy is never started.
/// The default games folder (<c>C:\GOG Games</c>) is a container: it is registered nowhere, only the folders of the games are roots.
/// </summary>
public sealed class GogProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<GogProvider> log) : ILauncherProvider
{
    public const string LauncherId = "gog";

    private const string GamesKey = @"SOFTWARE\GOG.com\Games";
    private const string ClientPathsKey = @"SOFTWARE\GOG.com\GalaxyClient\paths";
    private const int MaxIdLength = 20;
    private const string ClientName = "GOG GALAXY";

    private readonly object _scanGate = new();
    private volatile IReadOnlySet<string> _games = new HashSet<string>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots => DataFolder() is { } data ? [data] : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>The game's registry record of the last scan. An id that scan did not see is absent only after a complete scan.</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return _games.Contains(gameId)
            ? registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{GamesKey}\{gameId}") // an error is an exception = "present"
            : !_lastScanComplete;
    }, ct);

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\GOG.com\Galaxy" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        var clientFolder = ProviderReads.CleanFolder(ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, ClientPathsKey, "client", log));
        string? exe = clientFolder is null ? null : clientFolder + @"\GalaxyClient.exe";
        if (exe is not null && !ProviderReads.IsFile(files, exe))
        {
            exe = null;
            clientFolder = null;
        }

        var games = ReadGames(ct);
        _games = games.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        _lastScanComplete = !_scanIncomplete;
        if (exe is null && games.Count == 0)
        {
            return LauncherScan.NotFound;
        }

        var data = DataFolder();
        var entry = ProviderReads.FindUninstallEntry(registry, ClientName, log); // the Uninstall entry of the client: merged and marked as a launcher (F-068 FR-4)
        return new LauncherScan(true, exe, entry?.KeyName, clientFolder, data is null ? null : [data], null, games, LauncherId);
    }

    private List<LauncherGame> ReadGames(CancellationToken ct)
    {
        var result = new List<LauncherGame>();
        IReadOnlyList<string> names;
        try
        {
            names = registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry32, GamesKey);
        }
        catch (SystemIoException e)
        {
            if (e.Kind != IoErrorKind.NotFound)
            {
                _scanIncomplete = true;
                log.LogWarning(e, "GOG: the list of games cannot be read.");
            }

            return result;
        }

        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (name.Length is 0 or > MaxIdLength || !name.All(char.IsAsciiDigit))
            {
                continue; // not a game id
            }

            var key = $@"{GamesKey}\{name}";
            var id = ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, key, "gameID", log) ?? name;
            var title = ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, key, "gameName", log);
            if (id != name || string.IsNullOrWhiteSpace(title))
            {
                continue; // no id or no name: not shown (FR-6)
            }

            result.Add(new LauncherGame(
                id,
                title.Trim(),
                ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, key, "ver", log),
                InstallFolder: FolderOf(ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, key, "path", log)),
                FolderIsOwn: true,
                UninstallKeyName: id + "_is1",
                Removal: new LauncherRemoval(LauncherRemovalKind.NativeUninstaller)));
        }

        return result;
    }

    /// <summary>FR-6: the folder stays only if it exists or its volume is not here; the framework checks the rest (F-068 FR-3).</summary>
    private string? FolderOf(string? raw)
    {
        if (ProviderReads.CleanFolder(raw) is not { } folder)
        {
            return null;
        }

        try
        {
            return environment.GetVolumeForPath(folder) is null || files.GetEntry(folder) is not null ? folder : null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _scanIncomplete = true;
            log.LogInformation(e, "GOG: the folder '{Folder}' cannot be checked; the game gets no folder.", folder);
            return null;
        }
    }
}
