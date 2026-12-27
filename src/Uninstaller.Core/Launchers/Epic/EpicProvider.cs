using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Epic;

/// <summary>
/// F-064 (Epic): the Epic Games Launcher as a provider of F-068. Read-only. Games come from the manifests (<c>*.item</c>, JSON) in the launcher's
/// data folder; removal is the MANUAL mode (the launcher is opened, the user removes the game in its window). Manifest text is untrusted data.
/// </summary>
public sealed class EpicProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<EpicProvider> log) : ILauncherProvider
{
    public const string LauncherId = "epic";

    private const long MaxManifestBytes = 2 * 1024 * 1024;
    private const string LauncherName = "Epic Games Launcher";

    private readonly object _scanGate = new();
    private volatile IReadOnlyDictionary<string, string> _manifests = new Dictionary<string, string>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate

    public string Id => LauncherId;

    /// <summary>The data folder (manifests, caches of the launcher). The launcher's install folder is its own root and is not held.</summary>
    public IReadOnlyList<string> DefaultRoots => DataFolder() is { } data ? [data] : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>The manifest file of the last scan. An id that scan did not see is absent only after a complete scan; otherwise unknown = present.</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return _manifests.TryGetValue(gameId, out var manifest) ? files.Exists(manifest) : !_lastScanComplete;
    }, ct);

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\Epic\EpicGamesLauncher" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        var (installFolder, exe, keyName) = FindLauncher();
        if (exe is null)
        {
            return LauncherScan.NotFound;
        }

        var data = DataFolder();
        var games = new Dictionary<string, LauncherGame>(StringComparer.OrdinalIgnoreCase);
        var manifests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hidden = new List<string>(); // folders of installs that are not shown: incomplete, DLC, unusable manifests (S-05)
        if (data is not null)
        {
            ReadManifests(data + @"\Data\Manifests", games, manifests, hidden, ct);
        }

        _manifests = manifests;
        _lastScanComplete = !_scanIncomplete;
        // S-05: folders of installs that are not shown are roots of the launcher; when a manifest could not be read nothing is known about its
        // folder, so the whole default games container is protected as well (the games that become targets lie deeper and stay their own).
        var roots = hidden.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (_scanIncomplete && environment.GetKnownFolder(KnownFolder.ProgramFiles) is { Length: > 0 } programFiles)
        {
            roots.Add(programFiles.TrimEnd('\\') + @"\Epic Games");
        }

        return new LauncherScan(true, exe, keyName, installFolder, data is null ? null : [data], roots, [.. games.Values], LauncherId);
    }

    // ---- FR-1 ----

    private (string? InstallFolder, string? Exe, string? KeyName) FindLauncher()
    {
        var entry = ProviderReads.FindUninstallEntry(registry, LauncherName, log);
        var keyName = entry?.KeyName;
        var folder = entry?.InstallLocation;

        var candidates = new List<string>();
        if (folder is not null)
        {
            candidates.Add(folder);
        }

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
                    return (candidate, exe, keyName);
                }
            }
        }

        return default;
    }

    // ---- FR-2 ----

    private void ReadManifests(string folder, Dictionary<string, LauncherGame> games, Dictionary<string, string> manifests, List<string> hidden, CancellationToken ct)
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
                manifests[game.Id] = entry.Path;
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
