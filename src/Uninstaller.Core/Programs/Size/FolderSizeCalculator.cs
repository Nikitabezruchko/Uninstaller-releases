using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Size;

/// <summary>Sum of logical file sizes. <see cref="Approximate"/> — something could not be read, so the real size is not less than <see cref="Bytes"/>.</summary>
public sealed record FolderSize(long Bytes, bool Approximate);

/// <summary>
/// F-020 FR-4/FR-11: iterative walk over <see cref="IFileSystem.EnumerateDirectory"/> — read-only. Reparse points are never entered and
/// never counted (S-13); folders listed in <c>skipRoots</c> (roots of other programs) are skipped whole; the token is checked before each folder.
/// </summary>
public sealed class FolderSizeCalculator(IFileSystem fs, ILogger log)
{
    /// <returns>Null — the root does not exist or cannot be read.</returns>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public FolderSize? Calculate(NormalizedPath root, IReadOnlySet<string> skipRoots, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(skipRoots);
        long bytes = 0;
        var approximate = false;
        var stack = new Stack<string>();
        stack.Push(root.Value);
        var isRoot = true;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var folder = stack.Pop();
            IReadOnlyList<FileSystemEntry> children;
            try
            {
                children = fs.EnumerateDirectory(folder);
            }
            catch (SystemIoException e)
            {
                if (isRoot)
                {
                    log.LogDebug(e, "Size of {Folder} is unknown: the folder cannot be listed ({Kind}).", folder, e.Kind);
                    return null;
                }

                log.LogDebug(e, "Folder {Folder} cannot be listed ({Kind}); the size is approximate.", folder, e.Kind);
                approximate = true;
                continue;
            }

            isRoot = false;
            foreach (var child in children)
            {
                if (child.IsReparsePoint)
                {
                    continue; // S-13: only the link itself, size 0
                }

                if (!child.IsDirectory)
                {
                    bytes += child.Length;
                }
                else if (!skipRoots.Contains(child.Path))
                {
                    stack.Push(child.Path);
                }
            }
        }

        return new FolderSize(bytes, approximate);
    }
}
