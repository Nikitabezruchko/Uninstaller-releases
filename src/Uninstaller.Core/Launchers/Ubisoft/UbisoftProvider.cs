using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Ubisoft;

/// <summary>
/// F-065 (Ubisoft Connect): a provider of F-068. Read-only. Games are the install records of the launcher in the registry (32-bit view); each has
/// the Uninstall entry <c>Uplay Install &lt;id&gt;</c> (the merge key). Removal is the command of that entry: its exe must exist and be a plain
/// <c>.exe</c>, its arguments must carry the game id and only safe characters (the id becomes the <c>{id}</c> placeholder). Nothing is started here.
/// </summary>
public sealed class UbisoftProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<UbisoftProvider> log) : ILauncherProvider
{
    public const string LauncherId = "ubisoft";

    private const string LauncherKey = @"SOFTWARE\Ubisoft\Launcher";
    private const string InstallsKey = LauncherKey + @"\Installs";
    private const string UninstallPrefix = "Uplay Install ";
    private const string LauncherName = "Ubisoft Connect";
    private const int MaxIdLength = 20;

    private readonly object _scanGate = new();
    private volatile IReadOnlySet<string> _games = new HashSet<string>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate
    private readonly List<string> _protected = []; // under _scanGate: folders of install records that are not games (S-05)

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots => DataFolder() is { } data ? [data] : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>FR-4: the install record of the game. An id the last scan did not see is absent only after a complete scan; an error = "present".</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return _games.Contains(gameId)
            ? registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{InstallsKey}\{gameId}")
            : !_lastScanComplete;
    }, ct);

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.LocalAppData) is { Length: > 0 } local ? local.TrimEnd('\\') + @"\Ubisoft Game Launcher" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        _protected.Clear();
        var (folder, exe, keyName) = FindLauncher();
        var games = ReadGames(ct);
        _games = games.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        _lastScanComplete = !_scanIncomplete;
        if (exe is null && games.Count == 0 && _protected.Count == 0)
        {
            return LauncherScan.NotFound;
        }

        var data = DataFolder();
        return new LauncherScan(true, exe, keyName, folder, RootsWith(data), null, games, LauncherId);
    }

    private List<string>? RootsWith(string? data) => data is null && _protected.Count == 0 ? null : [.. (data is null ? [] : new[] { data }), .. _protected];

    private (string? Folder, string? Exe, string? KeyName) FindLauncher()
    {
        var entry = ProviderReads.FindUninstallEntry(registry, LauncherName, log);
        var folder = ProviderReads.CleanFolder(ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, LauncherKey, "InstallDir", log))
            ?? entry?.InstallLocation;
        if (folder is not null)
        {
            foreach (var name in new[] { "UbisoftConnect.exe", "upc.exe" })
            {
                if (ProviderReads.IsFile(files, folder + @"\" + name))
                {
                    return (folder, folder + @"\" + name, entry?.KeyName);
                }
            }
        }

        return (null, null, entry?.KeyName);
    }

    private List<LauncherGame> ReadGames(CancellationToken ct)
    {
        var result = new List<LauncherGame>();
        IReadOnlyList<string> names;
        try
        {
            names = registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry32, InstallsKey);
        }
        catch (SystemIoException e)
        {
            if (e.Kind != IoErrorKind.NotFound)
            {
                _scanIncomplete = true;
                log.LogWarning(e, "Ubisoft: the list of installs cannot be read.");
            }

            return result;
        }

        foreach (var id in names)
        {
            ct.ThrowIfCancellationRequested();
            if (id.Length is 0 or > MaxIdLength || !id.All(char.IsAsciiDigit))
            {
                // Not a game id, but the record may still name a folder: it stays protected as a foreign root of the launcher (S-05); it is no game.
                if (ProviderReads.CleanFolder(ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, $@"{InstallsKey}\{id}", "InstallDir", log)) is { } stray)
                {
                    _protected.Add(stray);
                }

                continue;
            }

            var raw = ProviderReads.ReadString(registry, RegistryHive.LocalMachine, RegistryView.Registry32, $@"{InstallsKey}\{id}", "InstallDir", log);
            var folder = ProviderReads.CleanFolder(raw); // '/' and the trailing slash are normalized here (S-19); the framework checks the rest
            var (keyName, title, removal) = ReadUninstall(id);
            title ??= folder is null ? null : folder[(folder.LastIndexOf('\\') + 1)..];
            title = string.IsNullOrWhiteSpace(title) ? "Ubisoft " + id : title; // AC-2: a game with a rejected folder is still shown, without a folder

            result.Add(new LauncherGame(id, title.Trim(), InstallFolder: folder, FolderIsOwn: true, UninstallKeyName: keyName, Removal: removal));
        }

        return result;
    }

    /// <summary>FR-3/FR-4: the Uninstall entry <c>Uplay Install &lt;id&gt;</c> → merge key, title, removal. No entry = manual mode; a refused command = no method.</summary>
    private (string? KeyName, string? Title, LauncherRemoval? Removal) ReadUninstall(string id)
    {
        var name = UninstallPrefix + id;
        (RegistryHive Hive, RegistryView View)? where;
        try
        {
            where = ProviderReads.FindUninstallKey(registry, name);
        }
        catch (SystemIoException e)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Ubisoft: the Uninstall entry of a game cannot be checked; no removal is offered.");
            return (null, null, null);
        }

        if (where is not { } at)
        {
            return (null, null, new LauncherRemoval(LauncherRemovalKind.Manual));
        }

        var key = $@"{ProviderReads.UninstallRoot}\{name}";
        var title = ProviderReads.ReadString(registry, at.Hive, at.View, key, "DisplayName", log);
        var command = ProviderReads.ReadString(registry, at.Hive, at.View, key, "UninstallString", log);
        return (name, string.IsNullOrWhiteSpace(title) ? null : title, CommandOf(command, id));
    }

    private LauncherRemoval? CommandOf(string? uninstallString, string id)
    {
        if (ProviderReads.SplitExeCommand(files, uninstallString) is not { } command || !IsAboutOnly(command.Arguments, id)
            || !command.Arguments.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '/' or '=' or ':' or '"'))
        {
            return null; // not a plain exe, or arguments that are not about this game / not plain text: no method (AC-5)
        }

        return new LauncherRemoval(LauncherRemovalKind.Command, command.Exe, ReplaceId(command.Arguments));
    }

    /// <summary>S1-1: the only number in the arguments is the whole id (not a part of a longer number, not twice): the command cannot address another game.</summary>
    private static bool IsAboutOnly(string arguments, string id) => System.Text.RegularExpressions.Regex.Matches(arguments, "[0-9]+") is [{ Value: var only }] && only == id;

    private static string ReplaceId(string arguments) => System.Text.RegularExpressions.Regex.Replace(arguments, "[0-9]+", "{id}");
}
