using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Launchers.Epic;

/// <summary>
/// P-98: the new launcher. Installed games are lines of <c>installations.jsonl</c> (a header, then records; the last one of an installationId
/// wins), titles come from the catalog cache. Read-only; every string is untrusted. The rule everywhere: not understood = no rights and present.
/// </summary>
public sealed partial class EpicProvider
{
    private const string EntryPrefix = "EpicGames-";
    private const long MaxJournalBytes = 16 * 1024 * 1024;
    private const long MaxCatalogBytes = 32 * 1024 * 1024;

    private volatile bool _journalMode;

    /// <summary>Every folder any read of the journal named: protected when it cannot be read or the launcher is not found.</summary>
    private volatile IReadOnlyList<(string? Game, string Dir)> _seen = [];

    /// <summary>Game id → every (installationId, folder) ever read for it: what proves it is still installed. Kept across scans.</summary>
    private volatile IReadOnlyDictionary<string, HashSet<(string InstallationId, string Dir)>> _known =
        new Dictionary<string, HashSet<(string, string)>>(StringComparer.OrdinalIgnoreCase);

    private sealed record Install(string InstallationId, string ArtifactId, string ItemId, string Namespace, string Dir, bool Complete, string? Version);

    private sealed record CatalogItem(string? Namespace, string? Title, bool IsGame, string? MainItemId);

    /// <param name="Clean">Every line was understood as a line; otherwise nothing in it can be relied on.</param>
    /// <param name="Installs">The last record of each installation.</param>
    /// <param name="Unknown">Installations whose last record has a shape this build does not know (perhaps a removal).</param>
    /// <param name="Tombstones">The part of <paramref name="Unknown"/> that says it was removed: an id, a time and <c>deleted: true</c>.</param>
    /// <param name="Dirs">Every folder any line named, with its installationId and game id.</param>
    private sealed record Journal(bool Clean, Dictionary<string, Install> Installs, HashSet<string> Unknown, HashSet<string> Tombstones,
        List<(string InstallationId, string Dir, string? ArtifactId)> Dirs);

    private string? LocalAppData() =>
        environment.GetKnownFolder(KnownFolder.LocalAppData) is { Length: > 0 } local ? local.TrimEnd('\\') : null;

    private string? JournalFolder() => LocalAppData() is { } local ? local + @"\com.epicgames.eglv2" : null;

    private void ScanJournal(IReadOnlyList<string> ownFolders, Dictionary<string, LauncherGame> games, List<string> hidden,
        IReadOnlyList<LauncherGame> oldGames, CancellationToken ct)
    {
        var journal = ReadAndKeepJournal();
        void Protect(string raw) => ProtectFolder(hidden, ownFolders, raw);

        if (!journal.Clean)
        {
            _scanIncomplete = true;
            foreach (var seen in _seen)
            {
                Protect(seen.Dir); // what was ever read stays protected: a failed read is not "no games"
            }

            return;
        }

        Remember(journal.Installs.Values);
        var unsettled = journal.Unknown.Where(id => !IsSettledRemoval(journal, id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var doubtful = journal.Dirs.Where(d => unsettled.Contains(d.InstallationId)).ToList();
        if (unsettled.Count > 0)
        {
            _scanIncomplete = true;
            log.LogWarning("Epic: {Count} installation records have an unknown shape; their games are not shown.", unsettled.Count);
            doubtful.ForEach(d => Protect(d.Dir));
        }

        // Folders other data claims: an install of an unknown state, a game of the old launcher.
        var claims = doubtful.Select(d => (Game: d.ArtifactId, Folder: ProviderReads.CleanFolder(d.Dir)))
            .Concat(oldGames.Select(g => (Game: (string?)g.Id, Folder: ProviderReads.CleanFolder(g.InstallFolder))))
            .ToList();

        var measured = ReadMeasuredSizes();
        var installs = journal.Installs.Values.ToList();
        var catalog = ReadCatalog();

        CatalogItem? Item(Install i) => catalog.GetValueOrDefault(i.ItemId) is { } item && item.Namespace == i.Namespace ? item : null;
        bool IsDlc(Install i) => Item(i)?.MainItemId is { } main && main != i.ItemId;
        bool DlcInsideItsGame(Install i) => IsDlc(i)
            && installs.Any(m => m.ItemId == Item(i)!.MainItemId && m.Namespace == i.Namespace && SameFolder(m.Dir, i.Dir));

        var others = installs.Where(i => !IsDlc(i)).ToList();
        foreach (var install in installs)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDlc(install) || !install.Complete)
            {
                if (!DlcInsideItsGame(install))
                {
                    Protect(install.Dir);
                }

                continue;
            }

            var same = others.Where(o => string.Equals(o.ArtifactId, install.ArtifactId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (games.ContainsKey(install.ArtifactId) || same.Any(o => !o.Complete))
            {
                Protect(install.Dir);
                continue;
            }

            // Two records of one game in one folder: the one whose proof is there speaks.
            if (same.Count > 1 && !HasProof(install) && same.Any(o => SameFolder(o.Dir, install.Dir) && HasProof(o)))
            {
                continue;
            }

            var keyName = EntryPrefix + install.ArtifactId;
            var (readable, entryName, entryFolder, hasEntry) = ReadEntry(keyName);
            var clean = ProviderReads.CleanFolder(install.Dir);
            var merged = hasEntry && (entryFolder is null || (clean is not null && SameFolder(entryFolder, clean)));
            var item = Item(install);
            var title = string.IsNullOrWhiteSpace(item?.Title) ? entryName : item.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                Protect(install.Dir); // without a name it is not shown: an internal id must not become a word for the leftover search
                continue;
            }

            var owns = readable && clean is not null && (!hasEntry || merged)
                && !LauncherUninstallMethod.IsBroadFolder(clean) && !ownFolders.Any(f => Overlap(f, clean))
                && !IsClaimed(claims, install.ArtifactId, clean) && !others.Any(o => o.InstallationId != install.InstallationId
                    && !(same.Contains(o) && SameFolder(o.Dir, clean)) && ProviderReads.CleanFolder(o.Dir) is { } dir && Overlap(dir, clean))
                && HasProof(install);
            if (!owns)
            {
                log.LogInformation("Epic: the folder of {Game} is not proven to be its own; it is only protected.", install.ArtifactId);
                Protect(install.Dir);
            }

            games[install.ArtifactId] = new LauncherGame(
                install.ArtifactId,
                title.Trim(),
                install.Version,
                measured.TryGetValue(install.ArtifactId, out var onDisk) ? onDisk : ReadSize(install.InstallationId),
                owns ? clean : null,
                FolderIsOwn: true,
                UninstallKeyName: merged ? keyName : null,
                // Its own entry holds Epic's uninstall command (as before the launcher was known); otherwise the user removes it in the launcher.
                Removal: new LauncherRemoval(merged ? LauncherRemovalKind.NativeUninstaller : LauncherRemovalKind.Manual),
                // Without the catalog a game with its own entry stays in "Games", as before; Unreal Engine is a tool.
                IsGame: item?.IsGame ?? (merged && !install.ArtifactId.StartsWith("UE_", StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// The old launcher is in charge, but there is (or was) a journal of the new one: its folders stay protected, and a game of the old
    /// launcher whose folder another record claims gets no rights.
    /// </summary>
    private void ProtectJournalFolders(IReadOnlyList<string> ownFolders, Dictionary<string, LauncherGame> games, List<string> hidden)
    {
        if (_seen.Count == 0 && !JournalFileExists())
        {
            return;
        }

        var journal = ReadAndKeepJournal();
        IEnumerable<(string? Game, string Dir)> read = _seen;
        if (!journal.Clean)
        {
            _scanIncomplete = true;
        }
        else
        {
            Remember(journal.Installs.Values); // presence of these games is judged by the journal too
            var unsettled = journal.Unknown.Where(id => !IsSettledRemoval(journal, id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _scanIncomplete |= unsettled.Count > 0;
            read = journal.Dirs.Where(d => !journal.Unknown.Contains(d.InstallationId) || unsettled.Contains(d.InstallationId))
                .Select(d => (d.ArtifactId, d.Dir));
        }

        var claims = read.Select(c => (c.Game, Folder: ProviderReads.CleanFolder(c.Dir))).ToList();
        foreach (var game in games.Values.ToList())
        {
            if (ProviderReads.CleanFolder(game.InstallFolder) is { } folder && IsClaimed(claims, game.Id, folder))
            {
                games[game.Id] = game with { InstallFolder = null };
                ProtectFolder(hidden, ownFolders, folder);
            }
        }

        foreach (var (id, folder) in claims)
        {
            if (folder is not null && !(id is not null && games.TryGetValue(id, out var game)
                && ProviderReads.CleanFolder(game.InstallFolder) is { } own && SameFolder(own, folder)))
            {
                ProtectFolder(hidden, ownFolders, folder);
            }
        }
    }

    /// <summary>Another game, or the same one elsewhere, has a claim inside, above or on the folder.</summary>
    private static bool IsClaimed(IEnumerable<(string? Game, string? Folder)> claims, string gameId, string folder) =>
        claims.Any(c => c.Folder is { } other && Overlap(other, folder)
            && !(string.Equals(c.Game, gameId, StringComparison.OrdinalIgnoreCase) && SameFolder(other, folder)));

    /// <summary>Makes the folder a root of the launcher. Only the launcher's own folders and what lies above them are left out (they would
    /// block the removal of the launcher itself); roots, system folders and odd names are judged by the path policy of the index.</summary>
    private static void ProtectFolder(List<string> hidden, IReadOnlyList<string> ownFolders, string raw)
    {
        if (ProviderReads.CleanFolder(raw) is { } dir
            && !ownFolders.Any(f => (f.TrimEnd('\\') + @"\").StartsWith(dir + @"\", StringComparison.OrdinalIgnoreCase)))
        {
            hidden.Add(dir);
        }
    }

    private bool JournalFileExists()
    {
        try
        {
            return JournalFolder() is { } folder && files.GetEntry(folder + @"\installations.jsonl") is not null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return true; // unknown: read it and fail there
        }
    }

    private Journal ReadAndKeepJournal()
    {
        var journal = ReadJournal();
        _seen = [.. _seen.Concat(journal.Dirs.Select(d => (d.ArtifactId, d.Dir))).Distinct()];
        return journal;
    }

    /// <summary>Absent only if the journal is fully understood and has nothing of the game, and its entry and its proof are gone.</summary>
    private bool IsPresentInJournal(string gameId)
    {
        var known = _known[gameId];
        if (ProviderReads.FindUninstallKey(registry, EntryPrefix + gameId) is not null)
        {
            return true;
        }

        var journal = ReadJournal();
        return !journal.Clean
            || journal.Installs.Values.Any(i => string.Equals(i.ArtifactId, gameId, StringComparison.OrdinalIgnoreCase))
            || known.Any(k => journal.Installs.ContainsKey(k.InstallationId)
                || (journal.Unknown.Contains(k.InstallationId) && !journal.Tombstones.Contains(k.InstallationId))
                || environment.GetVolumeForPath(k.Dir) is null || files.Exists(Proof(k.Dir, k.InstallationId)));
    }

    /// <summary>
    /// A removal record (<c>"deleted": true</c>) that the machine confirms: the game and its folders are known from earlier lines, every volume
    /// is here, no proof file and no Uninstall entry is left. The record is never believed on its own; a check that fails or cannot be made
    /// leaves the folders protected. A live installation of the same game (installed again) owns the entry, then only the old proof file counts.
    /// </summary>
    private bool IsSettledRemoval(Journal journal, string installationId)
    {
        if (!journal.Tombstones.Contains(installationId))
        {
            return false;
        }

        var places = journal.Dirs.Where(d => string.Equals(d.InstallationId, installationId, StringComparison.OrdinalIgnoreCase) && d.ArtifactId is not null)
            .Select(d => (Game: d.ArtifactId!, d.Dir))
            .Concat(_known.SelectMany(k => k.Value.Where(v => string.Equals(v.InstallationId, installationId, StringComparison.OrdinalIgnoreCase))
                .Select(v => (Game: k.Key, v.Dir))))
            .ToList();
        try
        {
            return places.Count > 0 && places.All(p =>
                ProviderReads.CleanFolder(p.Dir) is { } dir && environment.GetVolumeForPath(dir) is not null
                && !files.Exists(Proof(dir, installationId))
                && (journal.Installs.Values.Any(i => string.Equals(i.ArtifactId, p.Game, StringComparison.OrdinalIgnoreCase))
                    || ProviderReads.FindUninstallKey(registry, EntryPrefix + p.Game) is null));
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Epic: the removal of installation {Id} cannot be confirmed.", installationId);
            return false;
        }
    }

    private void Remember(IEnumerable<Install> installs)
    {
        var known = _known.ToDictionary(p => p.Key, p => new HashSet<(string, string)>(p.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var i in installs)
        {
            if (!known.TryGetValue(i.ArtifactId, out var set))
            {
                known[i.ArtifactId] = set = [];
            }

            set.Add((i.InstallationId, i.Dir.TrimEnd('\\')));
        }

        _known = known;
    }

    private static string Proof(string dir, string installationId) => $@"{dir.TrimEnd('\\')}\.egstore\{installationId}.manifest";

    /// <summary>The launcher's own file of this installation lies in the folder, and the volume is here.</summary>
    private bool HasProof(Install install) =>
        ProviderReads.CleanFolder(install.Dir) is { } dir && IsVolumeHere(dir)
        && ProviderReads.IsFile(files, Proof(dir, install.InstallationId));

    private static bool SameFolder(string a, string b) =>
        string.Equals(ProviderReads.CleanFolder(a) ?? a, ProviderReads.CleanFolder(b) ?? b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Equal, or one inside the other.</summary>
    private static bool Overlap(string a, string b)
    {
        var x = a.TrimEnd('\\') + @"\";
        var y = b.TrimEnd('\\') + @"\";
        return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
    }

    private (bool Readable, string? Name, string? Folder, bool Exists) ReadEntry(string keyName)
    {
        try
        {
            if (ProviderReads.FindUninstallKey(registry, keyName) is not { } at)
            {
                return (true, null, null, false);
            }

            var key = $@"{ProviderReads.UninstallRoot}\{keyName}";
            // Only a missing or blank InstallLocation counts as empty: an unreadable one is an error, a malformed one names another place.
            var location = registry.GetValue(at.Hive, at.View, key, "InstallLocation") switch
            {
                null => null,
                RegistryStringValue s => s.Value,
                RegistryExpandStringValue x => x.Value,
                _ => "?",
            };
            return (true, ProviderReads.ReadString(registry, at.Hive, at.View, key, "DisplayName", log),
                string.IsNullOrWhiteSpace(location) ? null : ProviderReads.CleanFolder(location) ?? location, true);
        }
        catch (SystemIoException e)
        {
            _scanIncomplete = true;
            log.LogWarning(e, "Epic: the Uninstall entry {Key} cannot be read.", keyName);
            return (false, null, null, false);
        }
    }

    private Journal ReadJournal()
    {
        var journal = new Journal(false, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase),
            new(StringComparer.OrdinalIgnoreCase), []);
        if (JournalFolder() is not { } folder || ReadSmallFile(folder + @"\installations.jsonl", MaxJournalBytes) is not { } bytes)
        {
            return journal;
        }

        var lines = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var clean = lines.Count > 0;
        var expected = 0;
        for (var n = 0; n < lines.Count; n++)
        {
            try
            {
                using var document = JsonDocument.Parse(lines[n], new JsonDocumentOptions { MaxDepth = 16 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    clean = false;
                }
                else if (n == 0)
                {
                    clean &= root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number
                        && version.TryGetInt32(out var v) && v == 1
                        && root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Number && entries.TryGetInt32(out expected);
                }
                else if (Text(root, "installationId") is not { } id || !LauncherUninstallMethod.IsValidGameId(id))
                {
                    clean = false;
                }
                else
                {
                    var dir = Text(root, "dir");
                    if (dir is not null)
                    {
                        journal.Dirs.Add((id, dir, Text(root, "artifactId") is { } a && LauncherUninstallMethod.IsValidGameId(a) ? a : null));
                    }

                    if (dir is not null && Text(root, "artifactId") is { } artifact && LauncherUninstallMethod.IsValidGameId(artifact)
                        && Text(root, "itemId") is { } item && Text(root, "namespace") is { } space
                        && root.TryGetProperty("complete", out var complete) && complete.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        journal.Unknown.Remove(id);
                        journal.Tombstones.Remove(id);
                        journal.Installs[id] = new Install(id, artifact, item, space, dir, complete.GetBoolean(), Text(root, "version"));
                    }
                    else
                    {
                        journal.Installs.Remove(id);
                        journal.Unknown.Add(id);
                        if (dir is null && Text(root, "writtenAt") is not null && !root.TryGetProperty("artifactId", out _)
                            && root.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True
                            && !root.TryGetProperty("complete", out _))
                        {
                            journal.Tombstones.Add(id);
                        }
                        else
                        {
                            journal.Tombstones.Remove(id);
                        }
                    }
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
            {
                clean = false;
            }
        }

        // Fewer lines than the header promises: the file is cut.
        clean &= lines.Count - 1 >= expected;
        if (!clean)
        {
            log.LogWarning("Epic: the journal of installations is damaged or of an unknown format.");
        }

        return journal with { Clean = clean };
    }

    /// <summary>Null if the file is missing, too big or cannot be read.</summary>
    private byte[]? ReadSmallFile(string path, long limit)
    {
        try
        {
            return files.GetEntry(path) is { IsDirectory: false } entry && entry.Length <= limit ? files.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Epic: {File} cannot be read.", path);
            return null;
        }
    }

    private JsonDocument? ReadJson(string path, long limit)
    {
        if (ReadSmallFile(path, limit) is not { } bytes)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException e)
        {
            log.LogInformation(e, "Epic: {File} is damaged.", path);
            return null;
        }
    }

    /// <summary>Titles and kinds by item id; best effort (a game without them is named by its Uninstall entry).</summary>
    private Dictionary<string, CatalogItem> ReadCatalog()
    {
        var result = new Dictionary<string, CatalogItem>(StringComparer.Ordinal);
        if (JournalFolder() is not { } folder)
        {
            return result;
        }

        using var document = ReadJson(folder + @"\cache\prod\catalog-cache.json", MaxCatalogBytes);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in items.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object || !property.Value.TryGetProperty("item", out var item)
                || item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var isGame = item.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array
                && categories.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.Object && Text(c, "path") == "games");
            var main = item.TryGetProperty("mainGameItem", out var m) && m.ValueKind == JsonValueKind.Object ? Text(m, "id") ?? string.Empty : null;
            result[property.Name] = new CatalogItem(Text(item, "namespace"), Text(item, "title"), isGame, main);
        }

        return result;
    }

    /// <summary>What the launcher measured on disk, by game id (the manifest summary is the whole build, with parts not installed).</summary>
    private Dictionary<string, long> ReadMeasuredSizes()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (JournalFolder() is not { } folder)
        {
            return result;
        }

        using var document = ReadJson(folder + @"\cache\disk-size-cache.json", MaxManifestBytes);
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("entries", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            // The number is written as a fraction ("123.0"), so it is read as a double.
            if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("app_id", out var app) && app.ValueKind == JsonValueKind.Object
                && Text(app, "appName") is { } name && entry.TryGetProperty("bytes", out var bytes) && bytes.ValueKind == JsonValueKind.Number
                && bytes.TryGetDouble(out var value) && value is > 0 and < 1e15)
            {
                result[name] = (long)value;
            }
        }

        return result;
    }

    private long? ReadSize(string installationId)
    {
        if (JournalFolder() is not { } folder)
        {
            return null;
        }

        using var document = ReadJson($@"{folder}\cache\manifest-summaries\{installationId}.json", MaxManifestBytes);
        return document?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("installSize", out var size)
            && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null;
    }
}
