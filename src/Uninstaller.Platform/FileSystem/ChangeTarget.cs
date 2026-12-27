using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>
/// An object opened for a change (FR-15, FR-16, FR-21) — the single place of the "no link in path" guarantee (S-13, ADR-009 p.3).
/// The volume root is opened by its literal root; the parent is opened relative to it without passing any reparse point
/// (OBJ_DONT_REPARSE, or segment by segment with FILE_OPEN_REPARSE_POINT and a check by handle); the last segment is opened
/// relative to the parent handle with FILE_OPEN_REPARSE_POINT, never followed. Every check and action uses these handles; there
/// is no fallback to an operation by path string. Holds every handle until disposed.
/// </summary>
internal sealed class ChangeTarget : IDisposable
{
    /// <summary>
    /// Root, parent and every walked segment. FILE_LIST_DIRECTORY is a data access: such an open takes part in the sharing check,
    /// so a held segment opened without FILE_SHARE_DELETE cannot be renamed or deleted by anyone until it is closed (FR-21).
    /// An open with FILE_READ_ATTRIBUTES alone would not take part in that check and would hold nothing.
    /// </summary>
    public const uint DirectoryAccess = Native.FileTraverse | Native.FileListDirectory | Native.FileReadAttributes;

    /// <summary>Destination parent of a move (design: rights to add are taken by the open, so a refusal shows up here).</summary>
    public const uint AddChildAccess = DirectoryAccess | Native.FileAddFile | Native.FileAddSubdirectory;

    /// <summary>OBJ_DONT_REPARSE rejected by the OS (pre-1803): remembered for the process, segment walk from then on.</summary>
    private static volatile bool s_dontReparseUnsupported;

    private readonly List<SafeFileHandle> _held = [];

    private ChangeTarget(LiteralPath path, SafeFileHandle root, SafeFileHandle parent)
    {
        Path = path;
        Root = root;
        Parent = parent;
    }

    public LiteralPath Path { get; }

    public SafeFileHandle Root { get; }

    /// <summary>Directory containing the last segment (the root for single-segment paths).</summary>
    public SafeFileHandle Parent { get; }

    /// <summary>Opens the volume root by its literal form ("\\?\C:\", "\\?\UNC\s\sh\"); subst letters pass (F-008 rejects them).</summary>
    /// <exception cref="SystemIoException">NotFound (no such volume), AccessDenied, Other.</exception>
    public static SafeFileHandle OpenRoot(LiteralPath path, uint access = DirectoryAccess)
    {
        var handle = Kernel32.CreateFile(
            path.RootWin32Extended,
            access | Native.Synchronize,
            Native.FileShareAll,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw NativeErrorMapper.Win32Exception(error, path.Display);
        }

        return handle;
    }

    /// <exception cref="SystemIoException">LinkInPath (any reparse point between the root and the last segment), NotFound
    /// (missing parent, or a file in the parent chain), AccessDenied (also: <paramref name="parentAccess"/> refused on the
    /// parent), Other.</exception>
    /// <param name="parentAccess">Access to the parent itself (<see cref="DirectoryAccess"/> or <see cref="AddChildAccess"/>).
    /// For a single-segment path the parent is the root; it is reopened with this access.</param>
    public static ChangeTarget OpenParent(LiteralPath path, bool forceSegmentWalk, uint parentAccess = DirectoryAccess)
    {
        // For a single-segment path the root is the parent: opened with the parent's access.
        var root = OpenRoot(path, path.Segments.Count <= 1 ? parentAccess : DirectoryAccess);
        if (path.Segments.Count <= 1)
        {
            return new ChangeTarget(path, root, root);
        }

        try
        {
            var names = path.Segments.Take(path.Segments.Count - 1).ToList();
            if (!forceSegmentWalk && !s_dontReparseUnsupported)
            {
                var status = NtFile.Open(
                    root,
                    string.Join('\\', names),
                    parentAccess,
                    Native.FileShareAll,
                    Native.FileOpen,
                    Native.FileDirectoryFile,
                    Native.ObjCaseInsensitive | Native.ObjDontReparse,
                    out var parent,
                    out _);
                if (status >= 0)
                {
                    return new ChangeTarget(path, root, parent!);
                }

                if (status == NtStatus.InvalidParameter)
                {
                    s_dontReparseUnsupported = true;
                }
                else if (status is NtStatus.ReparsePointEncountered or NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound
                         or NtStatus.NoSuchFile or NtStatus.NotADirectory)
                {
                    throw ParentError(status, path);
                }

                // Any other refusal (e.g. STATUS_IO_REPARSE_TAG_NOT_HANDLED: a segment with a tag no filter handles stops the
                // open before OBJ_DONT_REPARSE can report it — BUG-003-02): the segment walk opens every segment as itself
                // and reports the real category (LinkInPath for any reparse point, AccessDenied, ...).
            }

            return WalkSegments(path, root, names, parentAccess);
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    /// <summary>Opens a child of <see cref="Parent"/> as the object itself (FILE_OPEN_REPARSE_POINT). Null if it does not exist.</summary>
    public SafeFileHandle? TryOpenChild(string name, uint access, uint share, uint createOptions = 0)
    {
        var status = NtFile.Open(
            Parent, name, access, share, Native.FileOpen, createOptions | Native.FileOpenReparsePointOption,
            Native.ObjCaseInsensitive, out var handle, out _);
        if (status >= 0)
        {
            return handle;
        }

        if (status is NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.NoSuchFile)
        {
            return null;
        }

        throw NativeErrorMapper.NtException(status, Display(name));
    }

    public SafeFileHandle? TryOpenLast(uint access, uint share, uint createOptions = 0) => TryOpenChild(Path.Name, access, share, createOptions);

    /// <summary>Creates (FILE_CREATE) or opens-or-creates (FILE_OPEN_IF) a child of <see cref="Parent"/>; an existing child is
    /// opened as the object itself (FILE_OPEN_REPARSE_POINT).</summary>
    public SafeFileHandle CreateChild(string name, uint access, uint share, uint createDisposition, uint createOptions, out bool created)
    {
        var status = NtFile.Open(
            Parent, name, access, share, createDisposition, createOptions | Native.FileOpenReparsePointOption,
            Native.ObjCaseInsensitive, out var handle, out created);
        return status >= 0 ? handle! : throw NativeErrorMapper.NtException(status, Display(name));
    }

    /// <summary>Creates a NEW child of <see cref="Parent"/> (FILE_CREATE) with the given security from the first moment;
    /// anything existing at the name (a link included, never followed) — AlreadyExists.</summary>
    public SafeFileHandle CreateNewChild(string name, uint access, uint share, uint createOptions, IntPtr securityDescriptor)
    {
        var status = NtFile.Open(
            Parent, name, access, share, Native.FileCreate, createOptions | Native.FileOpenReparsePointOption,
            Native.ObjCaseInsensitive, out var handle, out _, securityDescriptor);
        return status >= 0 ? handle! : throw NativeErrorMapper.NtException(status, Display(name));
    }

    public void Dispose()
    {
        if (!ReferenceEquals(Parent, Root))
        {
            Parent.Dispose();
        }

        foreach (var handle in _held)
        {
            handle.Dispose();
        }

        Root.Dispose();
    }

    private string Display(string name) => Path.Parent().Child(name).Display;

    /// <summary>
    /// FR-21 fallback: every segment is opened relative to the previous one as the object itself and checked by handle; the
    /// handles are held until the change is done. They carry a data access (<see cref="DirectoryAccess"/>) and no
    /// FILE_SHARE_DELETE, so the sharing check refuses anyone a rename or delete of a held segment meanwhile.
    /// </summary>
    private static ChangeTarget WalkSegments(LiteralPath path, SafeFileHandle root, List<string> names, uint parentAccess)
    {
        var held = new List<SafeFileHandle>();
        var current = root;
        try
        {
            for (var i = 0; i < names.Count; i++)
            {
                var access = i == names.Count - 1 ? parentAccess : DirectoryAccess;
                var status = NtFile.Open(
                    current, names[i], access, Native.FileShareRead | Native.FileShareWrite, Native.FileOpen,
                    Native.FileOpenReparsePointOption, Native.ObjCaseInsensitive, out var next, out _);
                if (status is NtStatus.SharingViolation or NtStatus.AccessDenied)
                {
                    // The data access was refused: classify the segment by an attributes-only open (held for nothing), so a
                    // link or a file in the chain is reported as such; a refused directory keeps the original error.
                    ClassifyRefusedSegment(current, names[i], path);
                }

                if (status < 0)
                {
                    throw ParentError(status, path);
                }

                held.Add(next!);
                CheckSegment(HandleInfo.AttributeTag(next!, path.Display).FileAttributes, names[i], path);
                current = next!;
            }

            held.RemoveAt(held.Count - 1);
            var target = new ChangeTarget(path, root, current);
            target._held.AddRange(held);
            return target;
        }
        catch
        {
            foreach (var handle in held)
            {
                handle.Dispose();
            }

            throw;
        }
    }

    private static void CheckSegment(uint attributes, string name, LiteralPath path)
    {
        if ((attributes & Native.FileAttributeReparsePoint) != 0)
        {
            throw NativeErrorMapper.Create(IoErrorKind.LinkInPath, path.Display, $"A segment is a reparse point: '{name}'.");
        }

        if ((attributes & Native.FileAttributeDirectory) == 0)
        {
            throw NativeErrorMapper.Create(IoErrorKind.NotFound, path.Display, $"A segment is a file: '{name}'.");
        }
    }

    private static void ClassifyRefusedSegment(SafeFileHandle parent, string name, LiteralPath path)
    {
        var status = NtFile.Open(
            parent, name, Native.FileReadAttributes, Native.FileShareAll, Native.FileOpen,
            Native.FileOpenReparsePointOption, Native.ObjCaseInsensitive, out var probe, out _);
        if (status < 0)
        {
            return;
        }

        using (probe)
        {
            CheckSegment(HandleInfo.AttributeTag(probe!, path.Display).FileAttributes, name, path);
        }
    }

    private static SystemIoException ParentError(int status, LiteralPath path) => status switch
    {
        // A file in the parent chain: the path does not exist (as the fakes say), not "wrong entry type".
        NtStatus.NotADirectory => NativeErrorMapper.Create(IoErrorKind.NotFound, path.Display, null, Ntdll.RtlNtStatusToDosError(status)),
        _ => NativeErrorMapper.NtException(status, path.Display),
    };
}
