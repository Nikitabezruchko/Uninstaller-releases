using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// Subfolders (and folder links) of a folder, normalized, WITHOUT roots of programs outside the targets (F-029 FR-2): such a root is not a
/// candidate and is never entered. One instance per scan: every folder is listed once. Read-only.
/// </summary>
/// <param name="source">The provider name in the log.</param>
internal sealed class SubfolderListing(IFileSystem files, PathNormalizer normalizer, ForeignInstallIndex index, ILogger log,
    string source, Action<SystemIoException>? reportReadFailure = null)
{
    private readonly Dictionary<NormalizedPath, List<(FileSystemEntry Entry, NormalizedPath Path)>?> _listings = [];

    /// <summary>null = the folder cannot be listed (logged); single files are not searched by name (P-04 safety O-6).</summary>
    public IReadOnlyList<(FileSystemEntry Entry, NormalizedPath Path)>? Of(NormalizedPath folder)
    {
        if (!_listings.TryGetValue(folder, out var result))
        {
            _listings[folder] = result = List(folder);
        }

        return result;
    }

    private List<(FileSystemEntry Entry, NormalizedPath Path)>? List(NormalizedPath folder)
    {
        try
        {
            var result = new List<(FileSystemEntry, NormalizedPath)>();
            foreach (var entry in files.EnumerateDirectory(folder.Value).Where(e => e.IsDirectory))
            {
                var path = normalizer.Normalize(entry.Path, PathInputKind.Literal);
                if (!path.IsSuccess)
                {
                    log.LogInformation("Leftovers ({Source}): '{Path}' is not a path ({Reason}); skipped.", source, entry.Path, path.Reason);
                    continue;
                }

                var owners = index.GetOwners(path.Value);
                if (owners.Programs.Count == 0 || owners.HasTarget)
                {
                    result.Add((entry, path.Value));
                }
            }

            return result;
        }
        catch (SystemIoException e)
        {
            reportReadFailure?.Invoke(e);
            log.LogInformation(e, "Leftovers ({Source}): {Folder} cannot be listed ({Kind}); skipped.", source, folder, e.Kind);
            return null;
        }
    }
}
