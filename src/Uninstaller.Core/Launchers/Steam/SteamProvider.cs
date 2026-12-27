using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Launchers.Steam;

/// <summary>
/// F-063: Steam as a launcher provider (F-068). Reads the Steam folder, its library list and the app manifests; read-only.
/// A game is removed through Steam (<c>steam.exe steam://uninstall/&lt;id&gt;</c>, the template is a constant of this class; the id is a digit string).
/// Everything read from files and the registry is raw data: it is validated here and again by the framework (F-068 FR-3).
/// </summary>
public sealed partial class SteamProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<SteamProvider> log) : ILauncherProvider
{
    public const string LauncherId = "steam";

    private const long MaxLibraryFileBytes = 4 * 1024 * 1024;
    private const long MaxManifestBytes = 1024 * 1024;
    private const int MaxIdLength = 10;
    private const string RemovalTemplate = "steam://uninstall/{id}";
    private const string UninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>StateFlags bit StateFullyInstalled. A pending update (bit 2) does not hide a game (R1-3).</summary>
    private const long FullyInstalled = 4;

    /// <summary>Updating, paused, uninstalling, backing up, validating, downloading, staging, committing: the game is being changed; not shown.</summary>
    private const long BusyStates = 256 | 512 | 1024 | 2048 | 4096 | 65536 | 131072 | 262144 | 524288 | 1048576 | 2097152 | 4194304 | 8388608;

    /// <summary>Steamworks common redistributables, the Linux runtimes and Proton: tools of Steam, not games.</summary>
    private static readonly FrozenSet<string> ServiceAppIds =
        new[] { "1007", "228980", "1070560", "1391110", "1628350", "1493710", "2180100" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] ServiceNamePrefixes = ["Steamworks Common Redistributables", "Steam Linux Runtime"];

    private readonly object _scanGate = new();
    private volatile IReadOnlyDictionary<string, string> _manifests = new Dictionary<string, string>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots =>
        environment.GetKnownFolder(KnownFolder.ProgramFilesX86) is { Length: > 0 } programFiles
            ? [programFiles.TrimEnd('\\') + @"\Steam\steamapps", programFiles.TrimEnd('\\') + @"\Steam\userdata"]
            : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() => Scan(ct), ct);

    /// <summary>The presence mark (F-068 FR-10): the manifest file found by the last scan. An id the last scan did not see is absent
    /// only when that scan read the library list and every library completely; otherwise it is unknown = present (R1-2).</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return _manifests.TryGetValue(gameId, out var manifest) ? files.Exists(manifest) : !_lastScanComplete; // an I/O error is an exception = "present"
    }, ct);

    private LauncherScan Scan(CancellationToken ct)
    {
        lock (_scanGate)
        {
            return ScanCore(ct);
        }
    }

    private LauncherScan ScanCore(CancellationToken ct)
    {
        _scanIncomplete = false;
        if (FindSteamFolder() is not { } steam)
        {
            return LauncherScan.NotFound;
        }

        var steamExe = steam + @"\steam.exe";
        var libraries = ReadLibraries(steam, ct);
        var games = new Dictionary<string, LauncherGame>(StringComparer.Ordinal);
        var manifests = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal); // every app with a manifest, shown or not
        foreach (var library in libraries)
        {
            ReadManifests(library, steamExe, games, manifests, seen, ct);
        }

        AddLegacyEntries(steamExe, games, seen, ct);
        _manifests = manifests;
        _lastScanComplete = !_scanIncomplete;

        // S-05 (P-50 S1-1): the Steam folder itself is not a library root: Steam's own files belong to Steam as a target, while the games, the
        // workshop and the saves stay foreign. Its library is "steamapps"; "userdata" is data.
        var roots = libraries.Select(l => string.Equals(l, steam, StringComparison.OrdinalIgnoreCase) ? steam + @"\steamapps" : l).ToList();
        return new LauncherScan(true, steamExe, "Steam", steam, [steam + @"\userdata"], roots, [.. games.Values], LauncherId);
    }

    // ---- FR-1 ----

    private string? FindSteamFolder()
    {
        var candidates = new List<string?>
        {
            ReadString(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Valve\Steam", "SteamPath"),
            ReadString(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"),
            ReadString(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath"),
        };
        foreach (var raw in candidates)
        {
            if (CleanFolder(raw) is { } folder && IsDirectory(folder) && IsFile(folder + @"\steam.exe"))
            {
                return CanonicalCase(folder);
            }
        }

        return null;
    }

    /// <summary>The spelling stored by the file system (the registry value is often lower case); the given one when it cannot be told.</summary>
    private string CanonicalCase(string folder)
    {
        try
        {
            return files.TryGetLongPath(folder)?.TrimEnd('\\') is { Length: > 0 } stored && string.Equals(stored, folder, StringComparison.OrdinalIgnoreCase) ? stored : folder;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return folder;
        }
    }

    /// <summary>A drive-rooted folder with '\' separators and no '.'/'..' segments (S-19); '/' of Steam's registry value becomes '\'.</summary>
    private static string? CleanFolder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var path = raw.Trim().Replace('/', '\\').TrimEnd('\\');
        if (path.Length == 2 && path[1] == ':')
        {
            return null; // a volume root is not a Steam folder
        }

        return PathSyntax.IsDriveRooted(path + "\\") && path.Split('\\').All(s => s is not ("." or ".." or "")) ? path : null;
    }

    // ---- FR-2 ----

    private List<string> ReadLibraries(string steam, CancellationToken ct)
    {
        var result = new List<string> { steam };
        var file = steam + @"\steamapps\libraryfolders.vdf";
        try
        {
            if (files.GetEntry(file) is not { IsDirectory: false } entry)
            {
                return result;
            }

            if (entry.Length > MaxLibraryFileBytes)
            {
                log.LogError("Steam: {File} is larger than {Limit} bytes; the library list is not read, only the Steam folder is a library.", file, MaxLibraryFileBytes);
                _scanIncomplete = true;
                return result;
            }

            var parsed = VdfReader.Parse(Decode(files.ReadAllBytes(file)));
            if (!parsed.Complete)
            {
                log.LogError("Steam: {File} is damaged or cut; only the libraries read before the damage are used.", file);
                _scanIncomplete = true;
            }

            foreach (var (key, block) in parsed.Root.Get("libraryfolders")?.Children ?? [])
            {
                ct.ThrowIfCancellationRequested();
                if (key.Length == 0 || !key.All(char.IsAsciiDigit))
                {
                    continue; // "contentstatsid" and other service pairs
                }

                var raw = block.Value ?? block.GetString("path"); // the old format is "1" "D:\\Lib"
                if (raw is null)
                {
                    continue;
                }

                if (CleanFolder(raw) is not { } library)
                {
                    log.LogWarning("Steam: a library path in {File} is not an absolute folder; skipped.", file);
                }
                else if (!result.Contains(library, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(library);
                }
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            log.LogError(e, "Steam: {File} cannot be read; only the Steam folder (and what was read before) is a library.", file);
            _scanIncomplete = true;
        }

        return result;
    }

    // ---- FR-3 ----

    private void ReadManifests(string library, string steamExe, Dictionary<string, LauncherGame> games, Dictionary<string, string> manifests, HashSet<string> seen, CancellationToken ct)
    {
        var steamapps = library + @"\steamapps";
        IReadOnlyList<FileSystemEntry> entries;
        try
        {
            entries = files.EnumerateDirectory(steamapps);
        }
        catch (SystemIoException e)
        {
            if (e.Kind != IoErrorKind.NotFound)
            {
                log.LogWarning(e, "Steam: {Folder} cannot be listed; its games are skipped.", steamapps);
            }

            _scanIncomplete = true;
            return;
        }
        catch (ArgumentException e)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Steam: {Folder} is not a valid path; its games are skipped.", steamapps);
            return;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsDirectory || ManifestName().Match(entry.Name) is not { Success: true } name)
            {
                continue;
            }

            var id = name.Groups[1].Value;
            seen.Add(id); // an app with a manifest, even a damaged one, is not a legacy entry
            if (id.Length > MaxIdLength || games.ContainsKey(id))
            {
                continue; // too long to be an app id; or the same app in an earlier library
            }

            if (ReadGame(library, steamExe, id, entry) is { } game)
            {
                games[id] = game;
                manifests[id] = $@"{steamapps}\{entry.Name}";
            }
        }
    }

    private LauncherGame? ReadGame(string library, string steamExe, string id, FileSystemEntry entry)
    {
        if (entry.Length > MaxManifestBytes)
        {
            log.LogWarning("Steam: manifest {Manifest} is larger than {Limit} bytes; skipped.", entry.Path, MaxManifestBytes);
            _scanIncomplete = true;
            return null;
        }

        VdfParseResult parsed;
        try
        {
            parsed = VdfReader.Parse(Decode(files.ReadAllBytes(entry.Path)));
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogWarning(e, "Steam: manifest {Manifest} cannot be read; skipped.", entry.Path);
            _scanIncomplete = true;
            return null;
        }

        if (!parsed.Complete || parsed.Root.Get("AppState") is not { } state)
        {
            log.LogWarning("Steam: manifest {Manifest} is damaged; skipped.", entry.Path);
            _scanIncomplete = true;
            return null;
        }

        var name = state.GetString("name");
        if (state.GetString("appid") != id || string.IsNullOrWhiteSpace(name) || ServiceAppIds.Contains(id)
            || ServiceNamePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || !long.TryParse(state.GetString("StateFlags"), NumberStyles.None, CultureInfo.InvariantCulture, out var flags) || (flags & FullyInstalled) == 0 || (flags & BusyStates) != 0)
        {
            return null;
        }

        long? size = long.TryParse(state.GetString("SizeOnDisk"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
        return new LauncherGame(
            id,
            name.Trim(),
            SizeBytes: size,
            InstallFolder: InstallFolderOf(library, state.GetString("installdir")),
            UninstallKeyName: UninstallKeyNameOf(id),
            Removal: new LauncherRemoval(LauncherRemovalKind.Command, steamExe, RemovalTemplate));
    }

    /// <summary><c>&lt;library&gt;\steamapps\common\&lt;installdir&gt;</c>; installdir is ONE segment, otherwise the game has no folder.</summary>
    private string? InstallFolderOf(string library, string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return null;
        }

        if (installDir.IndexOfAny(['\\', '/']) >= 0 || installDir is "." or ".." || PathSyntax.CheckSegment(installDir) != PathRejectReason.None)
        {
            log.LogWarning("Steam: installdir '{InstallDir}' is not a single folder name; the game gets no folder.", installDir);
            return null;
        }

        return $@"{library}\steamapps\common\{installDir}";
    }

    // ---- FR-4 ----

    private static string UninstallKeyNameOf(string id) => "Steam App " + id;

    /// <summary>Uninstall entries "Steam App N" without a manifest stay games (without a folder): their presence mark is absent.</summary>
    private void AddLegacyEntries(string steamExe, Dictionary<string, LauncherGame> games, HashSet<string> seen, CancellationToken ct)
    {
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Registry64) })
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

            foreach (var keyName in names)
            {
                ct.ThrowIfCancellationRequested();
                if (SteamAppKey().Match(keyName) is not { Success: true } match || match.Groups[1].Value.Length > MaxIdLength
                    || seen.Contains(match.Groups[1].Value) || games.ContainsKey(match.Groups[1].Value))
                {
                    continue;
                }

                var id = match.Groups[1].Value;
                var display = ReadString(hive, view, $@"{UninstallRoot}\{keyName}", "DisplayName");
                games[id] = new LauncherGame(id, string.IsNullOrWhiteSpace(display) ? "Steam App " + id : display.Trim(), UninstallKeyName: keyName,
                    Removal: new LauncherRemoval(LauncherRemovalKind.Command, steamExe, RemovalTemplate));
            }
        }
    }

    // ---- helpers ----

    private string? ReadString(RegistryHive hive, RegistryView view, string subKey, string name)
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
            log.LogInformation(e, "Steam: registry value {Name} of {Key} cannot be read.", name, subKey);
            return null;
        }
    }

    private bool IsDirectory(string path) => Try(() => files.GetEntry(path) is { IsDirectory: true });

    private bool IsFile(string path) => Try(() => files.GetEntry(path) is { IsDirectory: false });

    private bool Try(Func<bool> query)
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

    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [GeneratedRegex(@"^appmanifest_([0-9]+)\.acf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ManifestName();

    [GeneratedRegex(@"^Steam App ([0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamAppKey();
}
