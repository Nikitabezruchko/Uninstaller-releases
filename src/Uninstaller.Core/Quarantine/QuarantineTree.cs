using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-041 FR-4: deleting a slot tree with the primitives of <see cref="IFileSystem"/> only. Nothing is opened, read or run; a link
/// (junction, symlink, anything reparse) is deleted itself and never entered (S-13); a directory is walked bottom-up with an
/// explicit stack (a tree under the root may be deeper than the call stack allows). The ReadOnly attribute of an object to delete
/// is cleared first.
/// </summary>
internal static class QuarantineTree
{
    private const FileAttributes Clearable =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    /// <summary>Deletes the object at <paramref name="path"/> (file, link or directory tree). A missing object is not an error.
    /// Not cancellable: a slot is deleted whole or the next run retries it.</summary>
    /// <exception cref="SystemIoException">Busy, AccessDenied, LinkInPath, WrongEntryType, ... of the first object that failed.</exception>
    public static void Delete(IFileSystem files, string path)
    {
        var start = files.GetEntry(path);
        if (start is null)
        {
            return;
        }

        var stack = new Stack<(FileSystemEntry Entry, bool Expanded)>();
        stack.Push((start, false));
        while (stack.Count > 0)
        {
            var (entry, expanded) = stack.Pop();
            try
            {
                if (entry.IsReparsePoint)
                {
                    ClearReadOnly(files, entry);
                    files.DeleteReparsePoint(entry.Path);
                }
                else if (!entry.IsDirectory)
                {
                    ClearReadOnly(files, entry);
                    files.DeleteFile(entry.Path);
                }
                else if (expanded)
                {
                    ClearReadOnly(files, entry);
                    files.DeleteEmptyDirectory(entry.Path);
                }
                else
                {
                    stack.Push((entry, true));
                    // ListQuarantineSource never resolves an ancestor through a link (a folder swapped for a junction meanwhile, R1-5).
                    foreach (var child in files.ListQuarantineSource(entry.Path))
                    {
                        stack.Push((child, false));
                    }
                }
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                // Already gone (a crash after a part of the deletion, or another process): the goal is reached.
            }
        }
    }

    private static void ClearReadOnly(IFileSystem files, FileSystemEntry entry)
    {
        if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
        {
            // O-2: a hard link in the slot to a file elsewhere shares its attributes; they are not changed through our name.
            if (!entry.IsDirectory && !entry.IsReparsePoint && files.GetObjectIdentity(entry.Path) is { HardLinkCount: > 1 })
            {
                throw new SystemIoException(IoErrorKind.AccessDenied, entry.Path, "A read-only file with several hard links is not changed.");
            }

            files.SetAttributes(entry.Path, entry.Attributes & Clearable);
        }
    }
}
