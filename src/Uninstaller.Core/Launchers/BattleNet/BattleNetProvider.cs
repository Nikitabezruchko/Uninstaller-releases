using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.BattleNet;

/// <summary>
/// F-085 (Battle.net): a provider of F-068. Read-only. A game is an Uninstall entry whose command starts the Blizzard uninstaller from
/// <c>%ProgramData%\Battle.net\Agent</c> and carries the product id; the entry itself is the merge key. The command is NOT taken as is:
/// its arguments must consist of a strict whitelist of tokens and the product id must occur exactly once as a whole word, then the template
/// is rebuilt from the validated tokens. <c>product.db</c> (closed format) is read only for the folder of a game without InstallLocation and
/// for protection; any failure leaves the game without a folder, never without protection of the known folders.
/// </summary>
public sealed partial class BattleNetProvider(IRegistry registry, IFileSystem files, ISystemEnvironment environment, ILogger<BattleNetProvider> log) : ILauncherProvider
{
    public const string LauncherId = "battlenet";

    private const string LauncherName = "Battle.net";
    private const string ClientExe = "Battle.net.exe";
    private const long MaxProductDbBytes = 16L * 1024 * 1024;
    private const int MaxRunLength = 520;
    private static readonly HashSet<string> ServiceProducts = new(StringComparer.Ordinal) { "agent", "bna", "battlenet", "battle_net", "blizzard_agent", "client" };

    private readonly object _scanGate = new();
    private volatile IReadOnlyDictionary<string, string> _games = new Dictionary<string, string>(); // product id -> Uninstall key name
    private volatile bool _lastScanComplete;
    private bool _scanIncomplete; // under _scanGate
    private readonly List<string> _protected = []; // under _scanGate: folders named by product.db that are not shown as a game's own folder (S-05)

    public string Id => LauncherId;

    public IReadOnlyList<string> DefaultRoots => DataFolder() is { } data ? [data] : [];

    public Task<LauncherScan> ScanAsync(CancellationToken ct) => Task.Run(() =>
    {
        lock (_scanGate)
        {
            return Scan(ct);
        }
    }, ct);

    /// <summary>FR-4: the Uninstall key of the game. An id the last scan did not see is absent only after a complete scan; an error = "present".</summary>
    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (!_games.TryGetValue(gameId, out var keyName))
        {
            return !_lastScanComplete;
        }

        try
        {
            return ProviderReads.FindUninstallKey(registry, keyName) is not null;
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Battle.net: the Uninstall key of a game cannot be checked; it counts as present.");
            return true;
        }
    }, ct);

    private string? DataFolder() =>
        environment.GetKnownFolder(KnownFolder.ProgramData) is { Length: > 0 } data ? data.TrimEnd('\\') + @"\Battle.net" : null;

    private LauncherScan Scan(CancellationToken ct)
    {
        _scanIncomplete = false;
        _protected.Clear();
        var data = DataFolder();
        var (folder, exe, keyName, clientFolder) = FindLauncher();
        var dataExists = data is not null && DirectoryExists(data);
        var uninstall = ProviderReads.EnumerateUninstall(registry, log, out var uninstallComplete);
        _scanIncomplete |= !uninstallComplete;
        var candidates = data is null ? new List<Candidate>() : ReadCandidates(uninstall, data, keyName, ct);
        var pairs = data is not null && dataExists ? ReadProductDbs(data) : null;
        var games = BuildGames(candidates, pairs, data, clientFolder);
        _games = games.ToDictionary(g => g.Id, g => g.UninstallKeyName!, StringComparer.Ordinal);
        _lastScanComplete = !_scanIncomplete;
        if (exe is null && keyName is null && !dataExists && games.Count == 0 && _protected.Count == 0)
        {
            return LauncherScan.NotFound;
        }

        List<string>? roots = data is null && _protected.Count == 0 ? null : [.. data is null ? [] : new[] { data }, .. _protected];
        return new LauncherScan(true, exe, keyName, folder, roots, null, games, LauncherId);
    }

    /// <summary>FR-1: the Uninstall entry "Battle.net"; the exe is accepted only when the file exists.</summary>
    private (string? Folder, string? Exe, string? KeyName, string? ClientFolder) FindLauncher()
    {
        var entry = ProviderReads.FindUninstallEntry(registry, LauncherName, log);
        if (entry?.InstallLocation is { } folder && ProviderReads.IsFile(files, folder + @"\" + ClientExe))
        {
            return (folder, folder + @"\" + ClientExe, entry.Value.KeyName, folder);
        }

        return (null, null, entry?.KeyName, entry?.InstallLocation); // S1-1: the client folder is known even when the exe is not found
    }

    /// <summary>An I/O error is not "no folder": the scan is incomplete and the launcher is reported as found (its roots stay protected).</summary>
    private bool DirectoryExists(string path)
    {
        try
        {
            return files.GetEntry(path) is { IsDirectory: true };
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return false;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Battle.net: the data folder cannot be checked; it is treated as present.");
            return true;
        }
    }

    private sealed record Candidate(string KeyName, string Id, string? Title, string? InstallLocation, LauncherRemoval Removal);

    /// <summary>FR-2/FR-5: entries whose command is the Blizzard uninstaller of the data folder with strictly valid arguments. Duplicated ids = ambiguous = none.</summary>
    private List<Candidate> ReadCandidates(List<(RegistryHive Hive, RegistryView View, string Name)> uninstall, string data, string? clientKey, CancellationToken ct)
    {
        var agent = data + @"\Agent\";
        var found = new List<Candidate>();
        foreach (var (hive, view, name) in uninstall)
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(name, clientKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = $@"{ProviderReads.UninstallRoot}\{name}";
            var command = ProviderReads.ReadString(registry, hive, view, key, "UninstallString", log);
            if (command is null || !command.Contains(agent, StringComparison.OrdinalIgnoreCase))
            {
                continue; // an ordinary program (FR-5)
            }

            var title = ProviderReads.ReadString(registry, hive, view, key, "DisplayName", log)?.Trim();
            if (string.Equals(title, LauncherName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ProviderReads.SplitExeCommand(files, command) is not { } split || !split.Exe.StartsWith(agent, StringComparison.OrdinalIgnoreCase))
            {
                _scanIncomplete = true; // exe missing, outside the Agent folder or unreadable: not a game (FR-5); cannot tell which, so the scan is incomplete
                log.LogInformation("Battle.net: the uninstall command of an entry is not a usable Agent uninstaller; it stays an ordinary entry.");
                continue;
            }

            if (ParseArguments(split.Arguments) is not { } parsed || ServiceProducts.Contains(parsed.Id))
            {
                log.LogInformation("Battle.net: the arguments of an Agent uninstall command are not on the whitelist or name a service product; ordinary entry.");
                continue;
            }

            var location = ProviderReads.CleanFolder(ProviderReads.ReadString(registry, hive, view, key, "InstallLocation", log));
            found.Add(new Candidate(name, parsed.Id, string.IsNullOrWhiteSpace(title) ? null : title,
                location, new LauncherRemoval(LauncherRemovalKind.Command, split.Exe, parsed.Template)));
        }

        var ambiguous = found.GroupBy(c => c.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        if (ambiguous.Count > 0)
        {
            log.LogWarning("Battle.net: {Count} product id(s) belong to more than one Uninstall entry; they are not shown as games.", ambiguous.Count);
        }

        return found.Where(c => !ambiguous.Contains(c.Id)).ToList();
    }

    /// <summary>The strict grammar: <c>--lang=xxXX</c>, <c>--uid=id</c> (exactly once), <c>--displayname="text"</c>; nothing else. The id is one whole word in the whole string.</summary>
    private static (string Id, string Template)? ParseArguments(string arguments)
    {
        string? lang = null, uid = null, display = null;
        var pos = 0;
        while (pos < arguments.Length)
        {
            if (arguments[pos] == ' ')
            {
                pos++;
                continue;
            }

            Match m;
            if ((m = LangToken().Match(arguments, pos)).Success && lang is null)
            {
                lang = m.Groups[1].Value;
            }
            else if ((m = UidToken().Match(arguments, pos)).Success && uid is null)
            {
                uid = m.Groups[1].Value;
            }
            else if ((m = DisplayToken().Match(arguments, pos)).Success && display is null)
            {
                display = m.Groups[1].Value;
            }
            else
            {
                return null;
            }

            pos += m.Length;
        }

        if (uid is null || !LauncherUninstallMethod.IsValidGameId(uid))
        {
            return null;
        }

        var occurrences = Regex.Matches(arguments, "(?<![A-Za-z0-9_])" + Regex.Escape(uid) + "(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (occurrences.Count != 1)
        {
            return null; // the id occurs in the language or the title, or twice: the command could address another product
        }

        var template = (lang is null ? string.Empty : $"--lang={lang} ") + "--uid={id}" + (display is null ? string.Empty : $" --displayname=\"{display}\"");
        return (uid, template);
    }

    [GeneratedRegex(@"\G--lang=([A-Za-z]{4})(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex LangToken();

    [GeneratedRegex(@"\G--uid=([a-z0-9_]{1,32})(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex UidToken();

    [GeneratedRegex("\\G--displayname=\"([A-Za-z0-9 ]{1,64})\"(?=\\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DisplayToken();

    private List<LauncherGame> BuildGames(List<Candidate> candidates, List<(string? Id, string Path)>? pairs, string? data, string? clientFolder)
    {
        var ids = candidates.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var result = new List<LauncherGame>();
        foreach (var c in candidates)
        {
            var folder = c.InstallLocation;
            if (folder is null && pairs is not null)
            {
                var own = pairs.Where(p => p.Id == c.Id).Select(p => ProviderReads.CleanFolder(p.Path)).Where(p => p is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                folder = own.Count == 1 && !Related(own[0]!, data) && !Related(own[0]!, clientFolder) ? own[0] : null; // two paths = no folder (never guess); S1-1: never the client or the data folder
            }

            result.Add(new LauncherGame(c.Id, c.Title ?? c.Id, InstallFolder: folder, FolderIsOwn: true, UninstallKeyName: c.KeyName, Removal: c.Removal));
        }

        // Every other folder named by product.db (a product without an entry, or another path of a shown game) stays protected, not shown.
        var shown = result.Where(g => g.InstallFolder is not null).Select(g => g.InstallFolder!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, path) in pairs ?? new List<(string? Id, string Path)>())
        {
            if (ProviderReads.CleanFolder(path) is { } clean && !shown.Contains(clean))
            {
                _protected.Add(clean);
            }
        }

        return result;
    }

    /// <summary>S1-1: equal to, an ancestor of or inside <paramref name="other"/> (case-insensitive, whole segments).</summary>
    private static bool Related(string path, string? other)
    {
        if (string.IsNullOrWhiteSpace(other))
        {
            return false;
        }

        var a = path.TrimEnd('\\') + @"\";
        var b = other.TrimEnd('\\') + @"\";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>R1-6: the Agent folder's product.db and the one in the data folder; both are read, a path stated twice for an id is the same path.</summary>
    private List<(string? Id, string Path)>? ReadProductDbs(string data)
    {
        var all = new List<(string? Id, string Path)>();
        var any = false;
        foreach (var file in new[] { data + @"\Agent\product.db", data + @"\product.db" })
        {
            if (ReadProductDb(file) is { } pairs)
            {
                any = true;
                all.AddRange(pairs);
            }
        }

        return any ? all : null;
    }

    /// <summary>
    /// FR-3: product.db is closed and binary; only printable strings are used. A path is bound to the nearest preceding id-like string
    /// (null if there was none). Too big, unreadable or without any path: the scan is incomplete and a warning is logged.
    /// </summary>
    private List<(string? Id, string Path)>? ReadProductDb(string path)
    {
        try
        {
            if (files.GetEntry(path) is not { IsDirectory: false } entry)
            {
                return null; // no file: nothing to read
            }

            if (entry.Length > MaxProductDbBytes)
            {
                _scanIncomplete = true;
                log.LogWarning("Battle.net: product.db is larger than {Limit} bytes; ignored.", MaxProductDbBytes);
                return null;
            }

            var text = Encoding.UTF8.GetString(files.ReadAllBytes(path));
            var pairs = new List<(string?, string)>();
            string? lastId = null;
            foreach (var run in Runs(text))
            {
                var drive = DrivePath().Match(run);
                if (drive.Success)
                {
                    pairs.Add((lastId, drive.Value));
                    lastId = null;
                }
                else if (IdLike().IsMatch(run))
                {
                    lastId = run; // the same id again keeps the binding; another id replaces it
                }
                else
                {
                    lastId = null; // R1-1: any other printable string between an id and a path breaks the binding
                }
            }

            if (pairs.Count == 0)
            {
                _scanIncomplete = true;
                log.LogWarning("Battle.net: product.db has no recognizable product path (unknown format).");
            }

            return pairs;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null; // no file: nothing to read
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException or InvalidOperationException)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Battle.net: product.db cannot be read; games without InstallLocation get no folder.");
            return null;
        }
    }

    private static IEnumerable<string> Runs(string text)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var printable = i < text.Length && text[i] >= ' ' && text[i] != '\u007f' && text[i] != '\uFFFD' && !char.IsControl(text[i]);
            if (printable && start < 0)
            {
                start = i;
            }
            else if (!printable && start >= 0)
            {
                if (i - start is >= 2 and <= MaxRunLength)
                {
                    yield return text[start..i];
                }

                start = -1;
            }
        }
    }

    [GeneratedRegex("[A-Za-z]:[\\\\/][^\\u0000-\\u001f\"<>|*?]*", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePath();

    [GeneratedRegex("^[a-z0-9_]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdLike();
}
