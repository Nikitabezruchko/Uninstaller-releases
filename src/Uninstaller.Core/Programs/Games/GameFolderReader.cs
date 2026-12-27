using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Games;

/// <summary>What was seen in a folder: paths relative to it ('\' separators, original case), files and directories apart.</summary>
internal sealed class FolderFacts
{
    public static FolderFacts Empty { get; } = new();

    public List<string> Files { get; } = [];

    public List<string> Directories { get; } = [];

    /// <summary>Entries taken into account over all listings (F-067 FR-2: at most <see cref="GameFolderReader.MaxEntries"/>).</summary>
    public int EntriesRead { get; set; }
}

/// <summary>
/// F-067 FR-2: a bounded, read-only look into a program folder. The root and subfolders up to 3 levels deep are listed; at most
/// <see cref="MaxEntries"/> entries are taken per program (names sorted, so the result is deterministic); reparse points are neither
/// followed nor reported (S-13). A folder that cannot be listed is skipped and logged (FR-7). Only <c>EnumerateDirectory</c> is called.
/// </summary>
internal static class GameFolderReader
{
    public const int MaxEntries = 500;
    public const int MaxDepth = 3;

    public static FolderFacts Read(IFileSystem files, string folder, ILogger log, CancellationToken ct)
    {
        var facts = new FolderFacts();
        var queue = new Queue<(string Path, string Relative, int Depth)>();
        queue.Enqueue((folder, string.Empty, 0));
        while (queue.Count > 0 && facts.EntriesRead < MaxEntries)
        {
            ct.ThrowIfCancellationRequested();
            var (path, relative, depth) = queue.Dequeue();
            IReadOnlyList<FileSystemEntry> entries;
            try
            {
                entries = files.EnumerateDirectory(path);
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                log.LogInformation(e, "Game detection: folder {Folder} cannot be listed; skipped.", path);
                continue;
            }

            foreach (var entry in entries.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (facts.EntriesRead >= MaxEntries)
                {
                    break;
                }

                facts.EntriesRead++;
                if (entry.IsReparsePoint)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                var rel = relative.Length == 0 ? entry.Name : relative + "\\" + entry.Name;
                if (!entry.IsDirectory)
                {
                    facts.Files.Add(rel);
                    continue;
                }

                facts.Directories.Add(rel);
                if (depth < MaxDepth)
                {
                    queue.Enqueue((path.TrimEnd('\\') + "\\" + entry.Name, rel, depth + 1));
                }
            }
        }

        return facts;
    }
}
