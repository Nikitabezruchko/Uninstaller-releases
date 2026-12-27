using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Riot;

/// <summary>
/// F-066 (Riot Client): a provider of F-068. Read-only. The client is found through the install list of Riot in ProgramData; games are the
/// product metadata files (<c>&lt;product&gt;.&lt;line&gt;.product_settings.yaml</c>, untrusted text). Removal is the client's own command whose
/// arguments are built ONLY from a product and a patchline that passed <c>[a-z0-9_]{1,40}</c>. Nothing is started here.
/// The file names, the yaml key and the command line are assumptions to be checked in the Sandbox (F-066 AC-11).
/// </summary>
public sealed partial class RiotProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<RiotProvider> log) : ILauncherProvider
{
    public const string LauncherId = "riot";

    private const string ClientExe = "RiotClientServices.exe";
    private const string MetadataSuffix = ".product_settings.yaml";
    private const string PathKey = "product_install_full_path:";
    private const string ContainerName = "Riot Games";
    private const long MaxFileBytes = 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> KnownProducts = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["valorant"] = "VALORANT",
        ["league_of_legends"] = "League of Legends",
        ["bacon"] = "Legends of Runeterra",
        ["legends_of_runeterra"] = "Legends of Runeterra",
    };

    private readonly object _scanGate = new();
    private volatile IReadOnlyDictionary<string, Known> _games = new Dictionary<string, Known>();
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate

    private sealed record Known(string MetadataFile, string? UninstallKey);

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots => [.. new[] { DataFolder(), UserDataFolder() }.OfType<string>()];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>FR-3: the Uninstall entry of the game when it existed at the scan, else its metadata file. An error = "present"; an unseen id is absent only after a complete scan.</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (!_games.TryGetValue(gameId, out var game))
        {
            return !_lastScanComplete;
        }

        return game.UninstallKey is { } key ? ProviderReads.FindUninstallKey(registry, key) is not null : files.Exists(game.MetadataFile);
    }, ct);

    [GeneratedRegex(@"^[a-z0-9_]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\" + ContainerName : null;

    /// <summary>P-53 safety O-1 (F-069): the user data of the Riot Client (sign-in session, settings) lives in <c>%LocalAppData%\Riot Games</c>.
    /// Protection only: it is never a root of a game or of the client.</summary>
    private string? UserDataFolder() =>
        environment.GetKnownFolder(KnownFolder.LocalAppData) is { Length: > 0 } local ? local.TrimEnd('\\') + @"\" + ContainerName : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        var data = DataFolder();
        if (data is null)
        {
            _games = new Dictionary<string, Known>();
            _lastScanComplete = false;
            return LauncherScan.NotFound;
        }

        var associated = new List<string>();
        var exe = FindClient(data, associated);
        var clientFolder = exe is null ? null : exe[..exe.LastIndexOf('\\')];
        if (clientFolder is not null && ProviderReads.CleanFolder(clientFolder) is null)
        {
            exe = clientFolder = null; // R1-7: a client in a volume root is not a usable install
        }

        var protectedFolders = new List<string>();
        var games = new List<LauncherGame>();
        var known = new Dictionary<string, Known>(StringComparer.Ordinal);
        ReadMetadata(data + @"\Metadata", clientFolder, data, exe is not null, games, known, protectedFolders, ct);

        // S1-1: the folders the install list names are products' folders; those that are not a shown game's folder stay somebody's.
        var shown = games.Select(g => g.InstallFolder).OfType<string>().ToList();
        foreach (var folder in associated.Where(a => ProviderReads.CleanFolder(a) is { } c && !shown.Any(s => Overlaps(c, s))))
        {
            Protect(folder, clientFolder, data, protectedFolders);
        }

        // S1-1: when something could not be read nothing is known about its folder: the shared container is protected as a whole
        // (the games that become targets lie deeper and stay their own, as with Epic).
        if (_scanIncomplete)
        {
            foreach (var container in Containers(clientFolder, data))
            {
                protectedFolders.Add(container);
            }
        }

        _games = known;
        _lastScanComplete = !_scanIncomplete;
        if (exe is null && protectedFolders.Count == 0)
        {
            return LauncherScan.NotFound;
        }

        // No client = no games shown (F-066 AC-1); the folders that are still somebody's stay protected (S-05).
        List<string> roots = [data, .. protectedFolders.Distinct(StringComparer.OrdinalIgnoreCase)];
        return new LauncherScan(true, exe, null, clientFolder, roots, null, games, LauncherId);
    }

    // ---- FR-1 ----

    private string? FindClient(string data, List<string> associated)
    {
        var list = data + @"\RiotClientInstalls.json";
        try
        {
            if (files.GetEntry(list) is not { IsDirectory: false } entry)
            {
                return null;
            }

            if (entry.Length > MaxFileBytes)
            {
                _scanIncomplete = true;
                log.LogWarning("Riot: the install list is larger than {Limit} bytes; ignored.", MaxFileBytes);
                return null;
            }

            using var document = JsonDocument.Parse(files.ReadAllBytes(list), new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                _scanIncomplete = true;
                return null;
            }

            foreach (var candidate in Candidates(document.RootElement, associated))
            {
                if (ProviderReads.CleanFolder(candidate) is { } path && path.EndsWith(@"\" + ClientExe, StringComparison.OrdinalIgnoreCase)
                    && IsFile(path))
                {
                    return path;
                }
            }
        }
        catch (Exception e) when (e is JsonException or SystemIoException or ArgumentException or InvalidOperationException)
        {
            _scanIncomplete = true; // R1-3: "cannot read" is not "no client"
            log.LogInformation(e, "Riot: the install list cannot be read; the client is not found.");
        }

        return null;
    }

    /// <summary>A file check that tells an error (the scan is incomplete) from "there is no such file".</summary>
    private bool IsFile(string path)
    {
        try
        {
            return files.GetEntry(path) is { IsDirectory: false };
        }
        catch (SystemIoException e)
        {
            _scanIncomplete |= e.Kind != IoErrorKind.NotFound;
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The shared container folders: the parent of the client folder if it is named <c>Riot Games</c>, and the one on the system drive.</summary>
    private static IEnumerable<string> Containers(string? clientFolder, string data)
    {
        if (clientFolder is not null && clientFolder[..clientFolder.LastIndexOf('\\')] is { Length: > 2 } parent
            && parent.EndsWith(@"\" + ContainerName, StringComparison.OrdinalIgnoreCase))
        {
            yield return parent;
        }

        yield return data[..2] + @"\" + ContainerName;
    }

    /// <summary>String values of the list (rc_default first); the keys and string values of nested objects ("associated client", keyed by path) go to <paramref name="associated"/> and the end.</summary>
    private static IEnumerable<string> Candidates(JsonElement root, List<string> associated)
    {
        var first = new List<string>();
        var rest = new List<string>();
        foreach (var property in root.EnumerateObject())
        {
            var target = property.NameEquals("rc_default") ? first : rest;
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
            {
                target.Add(text);
            }
            else if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var inner in property.Value.EnumerateObject())
                {
                    rest.Add(inner.Name);
                    associated.Add(inner.Name);
                    if (inner.Value.ValueKind == JsonValueKind.String && inner.Value.GetString() is { } value)
                    {
                        rest.Add(value);
                    }
                }
            }
        }

        return first.Concat(rest);
    }

    // ---- FR-2 ----

    private void ReadMetadata(string folder, string? clientFolder, string data, bool clientFound, List<LauncherGame> games,
        Dictionary<string, Known> known, List<string> protectedFolders, CancellationToken ct)
    {
        var entries = List(folder, clientFound);
        var yaml = entries.Where(e => !e.IsDirectory).ToList();
        foreach (var directory in entries.Where(e => e.IsDirectory))
        {
            yaml.AddRange(List(directory.Path).Where(e => !e.IsDirectory));
        }

        foreach (var file in yaml.Where(e => e.Name.EndsWith(MetadataSuffix, StringComparison.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            if (ReadFile(file) is not { } text)
            {
                continue;
            }

            var raw = ProductFolder(text);
            var stem = file.Name[..^MetadataSuffix.Length];
            var parts = stem.Split('.');
            if (parts.Length != 2 || !Token().IsMatch(parts[0]) || !Token().IsMatch(parts[1]))
            {
                log.LogInformation("Riot: metadata file {File} has an unusable product name; skipped.", file.Path);
                Protect(raw, clientFolder, data, protectedFolders);
                continue;
            }

            var (product, line) = (parts[0], parts[1]);
            if (product == "riot_client" || product.Contains("vanguard", StringComparison.Ordinal))
            {
                Protect(raw, clientFolder, data, protectedFolders); // not a game (F-070 handles anti-cheat)
                continue;
            }

            var id = product + "." + line;
            if (!clientFound || known.ContainsKey(id))
            {
                Protect(raw, clientFolder, data, protectedFolders);
                continue;
            }

            var gameFolder = OwnFolder(raw, clientFolder, data);
            var (keyName, title) = ReadUninstall(id);
            title = string.IsNullOrWhiteSpace(title) ? KnownProducts.GetValueOrDefault(product, product) : title.Trim();
            games.Add(new LauncherGame(id, title, InstallFolder: gameFolder, FolderIsOwn: true, UninstallKeyName: keyName,
                Removal: new LauncherRemoval(LauncherRemovalKind.Command, null, $"--uninstall-product={product} --uninstall-patchline={line}")));
            known[id] = new Known(file.Path, keyName);
        }
    }

    /// <param name="missingIsIncomplete">R1-3: a missing Metadata folder of a found client is "unknown", not "no games".</param>
    private IReadOnlyList<FileSystemEntry> List(string folder, bool missingIsIncomplete = false)
    {
        try
        {
            return files.EnumerateDirectory(folder);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            if (e is not SystemIoException { Kind: IoErrorKind.NotFound })
            {
                _scanIncomplete = true;
                log.LogWarning(e, "Riot: {Folder} cannot be listed; its games are skipped.", folder);
            }
            else if (missingIsIncomplete)
            {
                _scanIncomplete = true;
            }

            return [];
        }
    }

    /// <summary>The text of a metadata file; null (scan incomplete, diagnostic log) for a file over 1 MB or an unreadable one.</summary>
    private string? ReadFile(FileSystemEntry file)
    {
        if (file.Length > MaxFileBytes)
        {
            _scanIncomplete = true;
            log.LogWarning("Riot: metadata file {File} is larger than {Limit} bytes; skipped.", file.Path, MaxFileBytes);
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(files.ReadAllBytes(file.Path));
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Riot: metadata file {File} cannot be read; skipped.", file.Path);
            return null;
        }
    }

    /// <summary>The raw folder from the yaml key (quotes and yaml escapes removed); null if absent. Untrusted: checked again by the framework.</summary>
    private static string? ProductFolder(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(PathKey, StringComparison.Ordinal))
            {
                continue;
            }

            var value = trimmed[PathKey.Length..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                return value[1..^1].Replace(@"\\", @"\", StringComparison.Ordinal);
            }

            return value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : value;
        }

        return null;
    }

    /// <summary>AC-3: the game's own folder, never the shared <c>Riot Games</c> container, never the client's folder or one around/inside it, never Vanguard.</summary>
    private static string? OwnFolder(string? raw, string? clientFolder, string data)
    {
        if (ProviderReads.CleanFolder(raw) is not { } path)
        {
            return null;
        }

        var segments = path.Split('\\');
        if (segments[^1].Equals(ContainerName, StringComparison.OrdinalIgnoreCase) || segments.Any(s => s.Contains("Vanguard", StringComparison.OrdinalIgnoreCase))
            || Overlaps(path, data))
        {
            return null;
        }

        return clientFolder is not null && Overlaps(path, clientFolder) ? null : path;
    }

    private static bool Overlaps(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b + @"\", StringComparison.OrdinalIgnoreCase) || b.StartsWith(a + @"\", StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder of a record that is not shown stays somebody's (S-05): the launcher protects it as a foreign root. The container is never protected.</summary>
    private static void Protect(string? raw, string? clientFolder, string data, List<string> protectedFolders)
    {
        if (ProviderReads.CleanFolder(raw) is { } path && !path.EndsWith(@"\" + ContainerName, StringComparison.OrdinalIgnoreCase)
            && !Overlaps(path, data) && (clientFolder is null || !Overlaps(path, clientFolder)))
        {
            protectedFolders.Add(path);
        }
    }

    private (string? KeyName, string? Title) ReadUninstall(string id)
    {
        var name = "Riot Game " + id;
        try
        {
            if (ProviderReads.FindUninstallKey(registry, name) is not { } at)
            {
                return (null, null);
            }

            var title = ProviderReads.ReadString(registry, at.Hive, at.View, $@"{ProviderReads.UninstallRoot}\{name}", "DisplayName", log);
            return (name, title);
        }
        catch (SystemIoException e)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Riot: the Uninstall entry of a game cannot be checked.");
            return (null, null);
        }
    }
}
