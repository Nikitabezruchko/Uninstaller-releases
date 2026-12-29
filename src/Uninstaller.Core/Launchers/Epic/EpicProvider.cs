using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Epic;

/// <summary>
/// F-064 (Epic): the Epic Games Launcher as a provider of F-068. Read-only. Games come from the manifests (<c>*.item</c>, JSON) in the launcher's
/// data folder; removal is the MANUAL mode (the launcher is opened, the user removes the game in its window). Manifest text is untrusted data.
/// The new launcher (P-98) keeps a journal of installations instead; see <c>EpicProvider.Journal.cs</c>.
/// </summary>
public sealed partial class EpicProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<EpicProvider> log) : ILauncherProvider
{
    public const string LauncherId = "epic";

    private const long MaxManifestBytes = 2 * 1024 * 1024;
    private const string LauncherName = "Epic Games Launcher";

    private readonly object _scanGate = new();
    /// <summary>Every manifest ever read, by game id: its file and the folder it named.</summary>
    private volatile IReadOnlyDictionary<string, (string Path, string? Folder)> _manifests = new Dictionary<string, (string, string?)>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate

    public string Id => LauncherId;

    /// <summary>The data folders (manifests, journal, caches of both launchers). The launcher's install folder is its own root and is not held.</summary>
    public IReadOnlyList<string> DefaultRoots => [.. new[] { DataFolder(), JournalFolder() }.OfType<string>()];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>A game of the journal: the journal and its files; a game of a manifest ever seen: that file. An id never seen is
    /// absent only after a complete scan; otherwise unknown = present.</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        var seen = _manifests.TryGetValue(gameId, out var manifest);
        if (_known.ContainsKey(gameId))
        {
            // The journal speaks for its games; while the old launcher is in charge, its manifest does too.
            return (!_journalMode && seen && files.Exists(manifest.Path)) || IsPresentInJournal(gameId);
        }

        if (!seen)
        {
            return !_lastScanComplete;
        }

        return files.Exists(manifest.Path) || !IsRemovalOfAManifestGame(gameId, manifest.Folder);
    }, ct);

    /// <summary>A game of a manifest read before, which this scan did not see and the journal never named: its folder stays protected
    /// until its removal is confirmed (the move to the new launcher takes the manifests, not the games).</summary>
    private void ProtectRememberedManifests(List<string> hidden, IReadOnlyList<string> ownFolders, IReadOnlyCollection<string> read)
    {
        foreach (var (id, manifest) in _manifests)
        {
            if (manifest.Folder is { } folder && !read.Contains(id, StringComparer.OrdinalIgnoreCase)
                && (IsThere(manifest.Path) || (!_known.ContainsKey(id) && !IsRemovalOfAManifestGame(id, folder))))
            {
                ProtectFolder(hidden, ownFolders, folder);
            }
        }
    }

    /// <summary>An installation read from the journal before, not shown now, whose proof file is still there (or whose volume is away):
    /// its folder stays protected, whatever the journal says by now. Protection only, it gives no rights.</summary>
    private void ProtectRememberedInstalls(List<string> hidden, IReadOnlyList<string> ownFolders, Dictionary<string, LauncherGame> games)
    {
        foreach (var (installationId, raw) in _known.Values.SelectMany(v => v))
        {
            if (ProviderReads.CleanFolder(raw) is { } dir && !games.Values.Any(g => g.InstallFolder is { } shown && SameFolder(shown, dir))
                && (!IsVolumeHere(dir) || IsThere(Proof(dir, installationId))))
            {
                ProtectFolder(hidden, ownFolders, dir);
            }
        }
    }

    /// <summary>A volume that cannot be asked about counts as not here.</summary>
    private bool IsVolumeHere(string dir)
    {
        try
        {
            return environment.GetVolumeForPath(dir) is not null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A check that cannot be made counts as "the file is there".</summary>
    private bool IsThere(string path)
    {
        try
        {
            return files.Exists(path);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// A manifest that is gone does not yet mean the game is: moving to the new launcher takes the manifests away and leaves the games. It is
    /// removed only if no journal knows it, the manifests folder is still there and, once the new launcher appeared, the game's folder holds
    /// no launcher file.
    /// </summary>
    private bool IsRemovalOfAManifestGame(string gameId, string? folder)
    {
        var journalExists = JournalFileExists();
        if (journalExists)
        {
            var journal = ReadJournal();
            if (!journal.Clean || journal.Unknown.Any(id => !journal.Tombstones.Contains(id))
                || journal.Installs.Values.Any(i => string.Equals(i.ArtifactId, gameId, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        try
        {
            if (DataFolder() is not { } data || files.GetEntry(data + @"\Data\Manifests") is not { IsDirectory: true })
            {
                return false;
            }

            files.EnumerateDirectory(data + @"\Data\Manifests");
            if (!_journalMode && !journalExists && FindLauncher() is { Exe: not null, IsNew: false })
            {
                return true; // the old launcher alone: its manifest is the whole truth
            }

            if (ProviderReads.CleanFolder(folder) is not { } dir || environment.GetVolumeForPath(dir) is null)
            {
                return false;
            }

            var store = dir + @"\.egstore";
            return files.GetEntry(store) is null
                || !files.EnumerateDirectory(store).Any(e => e.Name.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Epic: the removal of {Game} cannot be confirmed.", gameId);
            return false;
        }
    }

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\Epic\EpicGamesLauncher" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        var (installFolder, exe, keyName, isNew) = FindLauncher();
        var data = DataFolder();
        string?[] own = [installFolder, LocalAppData() is { } local ? local + @"\Epic Games" : null, JournalFolder(), data];
        var ownFolders = own.OfType<string>().ToList();
        var hidden = new List<string>(); // folders of installs that are not shown: incomplete, DLC, unusable manifests (S-05)
        if (exe is null)
        {
            // Perhaps the launcher is only being updated: what its journal named stays protected.
            _lastScanComplete = false;
            foreach (var seen in _seen)
            {
                ProtectFolder(hidden, ownFolders, seen.Dir);
            }

            ProtectRememberedManifests(hidden, ownFolders, []);
            return hidden.Count == 0 ? LauncherScan.NotFound : new LauncherScan(false, LibraryRoots: hidden);
        }

        var games = new Dictionary<string, LauncherGame>(StringComparer.OrdinalIgnoreCase);
        var manifests = new Dictionary<string, (string Path, string? Folder)>(StringComparer.OrdinalIgnoreCase);
        if (isNew)
        {
            // What the old launcher left is stale: it only protects its folders. No old data = nothing is missing.
            var old = new Dictionary<string, LauncherGame>(StringComparer.OrdinalIgnoreCase);
            if (data is not null && ProviderReads.IsDirectory(files, data + @"\Data\Manifests"))
            {
                ReadManifests(data + @"\Data\Manifests", old, manifests, hidden, ct);
            }

            ScanJournal(ownFolders, games, hidden, [.. old.Values], ct);
            foreach (var game in old.Values)
            {
                if (ProviderReads.CleanFolder(game.InstallFolder) is { } folder && !(games.TryGetValue(game.Id, out var shown)
                    && shown.InstallFolder is { } taken && SameFolder(taken, folder)))
                {
                    ProtectFolder(hidden, ownFolders, folder);
                }
            }
        }
        else
        {
            if (data is not null)
            {
                ReadManifests(data + @"\Data\Manifests", games, manifests, hidden, ct);
            }

            ProtectJournalFolders(ownFolders, games, hidden);
        }

        _journalMode = isNew;

        // Manifests seen once are remembered: a change of the launcher between scans must not make their games "absent".
        var everSeen = new Dictionary<string, (string, string?)>(_manifests, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, manifest) in manifests)
        {
            everSeen[id] = manifest;
        }

        _manifests = everSeen;
        ProtectRememberedManifests(hidden, ownFolders, [.. manifests.Keys]);
        ProtectRememberedInstalls(hidden, ownFolders, games);
        _lastScanComplete = !_scanIncomplete;
        // S-05: folders of installs that are not shown are roots of the launcher; when a manifest could not be read nothing is known about its
        // folder, so the whole default games container is protected as well (the games that become targets lie deeper and stay their own).
        var roots = hidden.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (_scanIncomplete && environment.GetKnownFolder(KnownFolder.ProgramFiles) is { Length: > 0 } programFiles)
        {
            roots.Add(programFiles.TrimEnd('\\') + @"\Epic Games");
        }

        return new LauncherScan(true, exe, keyName, installFolder, DefaultRoots, roots, [.. games.Values], LauncherId);
    }

    // ---- FR-1 ----

    private (string? InstallFolder, string? Exe, string? KeyName, bool IsNew) FindLauncher()
    {
        // Both launchers register under one name; each entry is tied to the launcher its own data points to.
        var entries = LauncherEntries();
        var local = LocalAppData();
        var modernDefault = local is null ? null : local + @"\Epic Games\Launcher";

        // The new launcher first: after a migration the old files may still be there.
        foreach (var candidate in entries.Select(e => ProviderReads.CleanFolder(e.Folder)).Append(modernDefault).OfType<string>())
        {
            var exe = candidate + @"\EpicGamesLauncher.exe";
            if (ProviderReads.IsFile(files, exe))
            {
                var key = entries.FirstOrDefault(e => e.Folder is null
                    ? e.Commands.Any(c => IsInside(c, candidate))
                    : string.Equals(e.Folder, candidate, StringComparison.OrdinalIgnoreCase)).KeyName;
                return (candidate, exe, key, true);
            }
        }

        var candidates = entries.Select(e => ProviderReads.CleanFolder(e.Folder)).OfType<string>().ToList();
        if (environment.GetKnownFolder(KnownFolder.ProgramFilesX86) is { Length: > 0 } pf86)
        {
            candidates.Add(pf86.TrimEnd('\\') + @"\Epic Games\Launcher");
        }

        foreach (var candidate in candidates)
        {
            foreach (var bits in new[] { "Win64", "Win32" })
            {
                var exe = $@"{candidate}\Portal\Binaries\{bits}\EpicGamesLauncher.exe";
                if (ProviderReads.IsFile(files, exe))
                {
                    var key = entries.FirstOrDefault(e => string.Equals(e.Folder, candidate, StringComparison.OrdinalIgnoreCase)).KeyName
                        // The old installer may name a parent folder of the launcher.
                        ?? entries.FirstOrDefault(e => ProviderReads.CleanFolder(e.Folder) is { } above
                            && (candidate + @"\").StartsWith(above + @"\", StringComparison.OrdinalIgnoreCase)
                            && !(modernDefault is not null && e.Commands.Any(c => IsInside(c, modernDefault)))).KeyName
                        ?? entries.FirstOrDefault(e => e.Folder is null
                            && !(modernDefault is not null && e.Commands.Any(c => IsInside(c, modernDefault)))).KeyName;
                    return (candidate, exe, key, false);
                }
            }
        }

        return default;
    }

    private static bool IsInside(string command, string folder) =>
        command.TrimStart('"').StartsWith(folder + @"\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every Uninstall entry named like the launcher. Folder is null only if there is none; a malformed one stays as written.</summary>
    private List<(string KeyName, string? Folder, string[] Commands)> LauncherEntries()
    {
        var result = new List<(string, string?, string[])>();
        foreach (var (hive, view, name) in ProviderReads.EnumerateUninstall(registry, log, out _))
        {
            var key = $@"{ProviderReads.UninstallRoot}\{name}";
            string? Read(string value) => ProviderReads.ReadString(registry, hive, view, key, value, log);
            if (!string.Equals(Read("DisplayName")?.Trim(), LauncherName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var location = Read("InstallLocation");
            result.Add((name, string.IsNullOrWhiteSpace(location) ? null : ProviderReads.CleanFolder(location) ?? location,
                [.. new[] { Read("UninstallString"), Read("DisplayIcon") }.OfType<string>()]));
        }

        return result;
    }

    // ---- FR-2 ----

    private void ReadManifests(string folder, Dictionary<string, LauncherGame> games, Dictionary<string, (string Path, string? Folder)> manifests, List<string> hidden, CancellationToken ct)
    {
        IReadOnlyList<FileSystemEntry> entries;
        try
        {
            entries = files.EnumerateDirectory(folder);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _scanIncomplete = true; // a missing folder of a found launcher is "unknown", not "no games" (R1-4)
            if (e is not SystemIoException { Kind: IoErrorKind.NotFound })
            {
                log.LogWarning(e, "Epic: {Folder} cannot be listed; its games are skipped.", folder);
            }

            return;
        }

        foreach (var entry in entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".item", StringComparison.OrdinalIgnoreCase)))
        {
            ct.ThrowIfCancellationRequested();
            if (ReadGame(entry, hidden) is { } game && !games.ContainsKey(game.Id))
            {
                games[game.Id] = game;
                manifests[game.Id] = (entry.Path, game.InstallFolder);
            }
        }
    }

    private LauncherGame? ReadGame(FileSystemEntry entry, List<string> hidden)
    {
        if (entry.Length > MaxManifestBytes)
        {
            _scanIncomplete = true;
            log.LogWarning("Epic: manifest {Manifest} is larger than {Limit} bytes; skipped.", entry.Path, MaxManifestBytes);
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(files.ReadAllBytes(entry.Path), new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("The manifest is not an object.");
            }

            var root = document.RootElement;
            var id = Text(root, "AppName");
            var name = Text(root, "DisplayName");
            var main = Text(root, "MainGameAppName");
            if (id is null || !LauncherUninstallMethod.IsValidGameId(id) || string.IsNullOrWhiteSpace(name)
                || Flag(root, "bIsIncompleteInstall") || (!string.IsNullOrEmpty(main) && !string.Equals(main, id, StringComparison.OrdinalIgnoreCase)))
            {
                // Not shown, but the folder is still somebody's: it is protected as a root of the launcher (S-05, F-064 "Безопасность").
                if (Text(root, "InstallLocation") is { Length: > 0 } hiddenFolder)
                {
                    hidden.Add(hiddenFolder);
                }

                return null; // an incomplete install, a DLC, or a manifest without an id or a name
            }

            return new LauncherGame(
                id,
                name.Trim(),
                Text(root, "AppVersionString"),
                root.TryGetProperty("InstallSize", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null,
                Text(root, "InstallLocation"),
                FolderIsOwn: true,
                Removal: new LauncherRemoval(LauncherRemovalKind.Manual),
                IsGame: HasCategory(root, "games"));
        }
        catch (Exception e) when (e is JsonException or SystemIoException or ArgumentException or InvalidOperationException)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Epic: manifest {Manifest} is damaged or unreadable; skipped.", entry.Path);
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool HasCategory(JsonElement root, string category) =>
        root.TryGetProperty("AppCategories", out var list) && list.ValueKind == JsonValueKind.Array
        && list.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && string.Equals(c.GetString(), category, StringComparison.OrdinalIgnoreCase));
}
