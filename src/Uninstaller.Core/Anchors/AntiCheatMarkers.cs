using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Anchors;

/// <summary>A marker file found in a root: the entry of the catalog and the path of the file relative to the root.</summary>
public sealed record MarkerHit(string AntiCheatId, string Marker);

/// <summary>The result of one walk. <see cref="Complete"/> = false: the budget ran out or something could not be read — the absence of a marker proves nothing.</summary>
public sealed record MarkerScan(IReadOnlyList<MarkerHit> Hits, bool Complete)
{
    public bool Has(string antiCheatId) => Hits.Any(h => h.AntiCheatId == antiCheatId);
}

/// <summary>
/// F-070 FR-2 / FR-3: THE ONE walk for marker files (the same for the target before the uninstall and for the programs that stay).
/// Breadth-first through <see cref="IFileSystem.EnumerateDirectory"/> (so a deep subtree cannot use up the budget before the shallow
/// levels), depth ≤ <see cref="MaxDepth"/>, ≤ <see cref="MaxEntries"/> entries, links are never entered and never count as a marker,
/// read-only. Anything that cannot be read, or an exhausted budget, makes the scan incomplete (fail-closed for the caller).
/// </summary>
public static class AntiCheatMarkers
{
    public const int MaxDepth = 4;
    public const int MaxEntries = 2000;
    public const string AnchorKind = "AntiCheat";

    /// <summary>All catalog entries in one pass over the root.</summary>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static MarkerScan Scan(IFileSystem fileSystem, string root, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        var hits = new List<MarkerHit>();
        var complete = true;
        try
        {
            if (fileSystem.GetEntry(root) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return new MarkerScan([], false);
            }

            var seen = 0;
            var level = new List<(string Path, string Relative)> { (root, "") };
            for (var depth = 1; depth <= MaxDepth && level.Count > 0; depth++)
            {
                var next = new List<(string Path, string Relative)>();
                foreach (var (folder, relative) in level)
                {
                    ct.ThrowIfCancellationRequested();
                    IReadOnlyList<FileSystemEntry> entries;
                    try
                    {
                        entries = fileSystem.EnumerateDirectory(folder);
                    }
                    catch (SystemIoException)
                    {
                        complete = false;
                        continue;
                    }

                    foreach (var entry in entries)
                    {
                        if (++seen > MaxEntries)
                        {
                            return new MarkerScan(hits, false);
                        }

                        var path = relative.Length == 0 ? entry.Name : $@"{relative}\{entry.Name}";
                        if (entry.IsReparsePoint)
                        {
                            complete = false; // a link is never entered: what lies behind it is unknown
                            continue;
                        }

                        if (entry.IsDirectory)
                        {
                            next.Add((entry.Path, path));
                        }
                        else
                        {
                            AddHit(hits, entry.Name, path);
                        }
                    }
                }

                level = next;
            }
        }
        catch (SystemIoException)
        {
            return new MarkerScan(hits, false);
        }

        return new MarkerScan(hits, complete);
    }

    private static void AddHit(List<MarkerHit> hits, string name, string relative)
    {
        foreach (var entry in AntiCheatCatalog.All)
        {
            if (entry.Markers.Any(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)) && !hits.Any(h => h.AntiCheatId == entry.Id))
            {
                // The anchor format splits on ';' (legal in folder names): then only the file name is kept.
                hits.Add(new MarkerHit(entry.Id, relative.Contains(';', StringComparison.Ordinal) ? name : relative));
            }
        }
    }

    /// <summary>What a direct look at the typical places of the markers says about ONE catalog entry (independent of the walk budget).</summary>
    public enum Proof { None, Found, Unknown }

    /// <summary>
    /// S1-1: <c>&lt;root&gt;\&lt;marker&gt;</c> and <c>&lt;root&gt;\&lt;folder&gt;\&lt;marker&gt;</c> for the marker folders of the entry, a few GetEntry calls. A file = Found; a link, a directory instead
    /// of a file, or a read error on such a place (or on its folder) = Unknown (fail-closed); nothing = None.
    /// </summary>
    public static Proof Probe(IFileSystem fileSystem, string root, AntiCheatEntry entry)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(entry);
        var result = Proof.None;
        var folders = new List<string> { root.TrimEnd((char)92) };
        foreach (var name in entry.MarkerFolders)
        {
            var folder = $@"{folders[0]}\{name}";
            try
            {
                if (fileSystem.GetEntry(folder) is { } found)
                {
                    if (found.IsReparsePoint || !found.IsDirectory)
                    {
                        result = Proof.Unknown;
                        continue;
                    }

                    folders.Add(folder);
                }
            }
            catch (SystemIoException)
            {
                result = Proof.Unknown;
            }
        }

        foreach (var folder in folders)
        {
            foreach (var marker in entry.Markers)
            {
                try
                {
                    if (fileSystem.GetEntry($@"{folder}\{marker}") is { } file)
                    {
                        if (file is { IsDirectory: false, IsReparsePoint: false })
                        {
                            return Proof.Found;
                        }

                        result = Proof.Unknown;
                    }
                }
                catch (SystemIoException)
                {
                    result = Proof.Unknown;
                }
            }
        }

        return result;
    }

    public static string FormatAnchor(string antiCheatId, string root, string marker) => $"{antiCheatId};{root};{marker}";

    /// <summary>"{id};{root};{marker}": the id has no ';', the marker (a relative path of a file name from the walk) has none either; the root may.</summary>
    public static bool TryParseAnchor(ExtraAnchor anchor, out string antiCheatId, out string root, out string marker)
    {
        antiCheatId = root = marker = "";
        if (anchor.Kind != AnchorKind)
        {
            return false;
        }

        var first = anchor.Value.IndexOf(';');
        var last = anchor.Value.LastIndexOf(';');
        if (first <= 0 || last <= first + 1 || last == anchor.Value.Length - 1)
        {
            return false;
        }

        antiCheatId = anchor.Value[..first];
        root = anchor.Value[(first + 1)..last];
        marker = anchor.Value[(last + 1)..];
        return AntiCheatCatalog.Find(antiCheatId) is not null;
    }
}
