using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>
/// Mutations (FR-15–FR-18, FR-21). Every one opens its object through <see cref="ChangeTarget"/>, checks type/tag/attributes by
/// that handle and acts by the same handle (SetFileInformationByHandle for disposition/attributes/size, NtSetInformationFile for
/// rename relative to the destination parent handle, SetSecurityInfo, WriteFile); nothing is re-resolved by a path string
/// between the check and the action.
/// </summary>
public sealed partial class WindowsFileSystem
{
    private const uint DeleteAccess = Native.Delete | Native.FileReadAttributes;
    private const string ProtectedDacl = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    private const string UsersReadAce = "(A;OICI;0x1200a9;;;BU)";

    public void CreateDirectory(string path) => CreateDirectories(LiteralPath.Parse(path));

    public void CreateRestoreDirectory(string path) => CreateDirectories(LiteralPath.Parse(path, quarantineSource: true));

    private static void CreateDirectories(LiteralPath parsed)
    {
        using var root = ChangeTarget.OpenRoot(parsed);
        if (parsed.IsRoot)
        {
            return;
        }

        // Segment by segment from the root, every segment opened relative to the previous one as the object itself.
        var held = new List<SafeFileHandle>();
        try
        {
            var current = root;
            for (var i = 0; i < parsed.Segments.Count; i++)
            {
                var isLast = i == parsed.Segments.Count - 1;
                var next = OpenOrCreateSegment(current, parsed, i, isLast);
                held.Add(next);
                current = next;
            }
        }
        finally
        {
            foreach (var handle in held)
            {
                handle.Dispose();
            }
        }
    }

    public void CreateProtectedDirectory(string path, bool grantUsersRead)
    {
        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            using (ChangeTarget.OpenRoot(parsed))
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be protected.");
            }
        }

        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        SafeFileHandle handle;
        try
        {
            handle = target.CreateChild(
                parsed.Name,
                Native.WriteDac | Native.WriteOwner | Native.ReadControl | Native.FileReadAttributes,
                Native.FileShareRead | Native.FileShareWrite,
                Native.FileOpenIf,
                Native.FileDirectoryFile,
                out _);
        }
        catch (SystemIoException e) when (e.NativeErrorCode == Win32Error.Directory)
        {
            throw Error(IoErrorKind.WrongEntryType, parsed, "A file exists with this name.");
        }

        using (handle)
        {
            var tag = HandleInfo.AttributeTag(handle, parsed.Display);
            if (Has(tag.FileAttributes, Native.FileAttributeReparsePoint) || !Has(tag.FileAttributes, Native.FileAttributeDirectory))
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a plain directory; the ACL is never applied through a link.");
            }

            ProtectedDirectoryAcl.Apply(handle, ProtectedDacl + (grantUsersRead ? UsersReadAce : string.Empty), parsed.Display);
        }
    }

    public void CreateNewProtectedDirectory(string path, bool grantUsersRead)
    {
        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            using (ChangeTarget.OpenRoot(parsed))
            {
                throw Error(IoErrorKind.AlreadyExists, parsed, "A volume root always exists.");
            }
        }

        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);

        // FILE_CREATE with the descriptor in OBJECT_ATTRIBUTES: the directory never exists with any other owner or DACL;
        // an existing entry of any kind (a link included, never followed) is OBJECT_NAME_COLLISION — AlreadyExists.
        ProtectedDirectoryAcl.WithDescriptor(ProtectedDacl + (grantUsersRead ? UsersReadAce : string.Empty), parsed.Display, descriptor =>
        {
            using var handle = target.CreateNewChild(
                parsed.Name, Native.FileReadAttributes, Native.FileShareRead | Native.FileShareWrite, Native.FileDirectoryFile, descriptor);
        });
    }

    public void SetAttributes(string path, FileAttributes attributes)
    {
        if ((attributes & ~SettableAttributes) != 0)
        {
            throw new ArgumentException($"Only {SettableAttributes} can be set; got {attributes}.", nameof(attributes));
        }

        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            using (ChangeTarget.OpenRoot(parsed))
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be changed.");
            }
        }

        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        using var handle = target.TryOpenLast(Native.FileWriteAttributes | Native.FileReadAttributes, Native.FileShareAll)
            ?? throw Error(IoErrorKind.NotFound, parsed);
        var current = HandleInfo.Basic(handle, parsed.Display);
        var kept = current.FileAttributes & (Native.FileAttributeTemporary | Native.FileAttributeOffline);
        var value = (uint)attributes | kept;
        var info = new FileBasicInformation { FileAttributes = value == 0 ? Native.FileAttributeNormal : value };
        SetInformation(handle, Native.FileBasicInfo, ref info, parsed);
    }

    public void Move(string sourcePath, string destinationPath) => Rename(sourcePath, destinationPath, null);

    public void MoveToQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false) => Rename(sourcePath, destinationPath, expectedAttributes, expectedIdentity, requireEmpty);

    public void MoveFromQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity expectedIdentity) =>
        Rename(sourcePath, destinationPath, expectedAttributes, expectedIdentity, restore: true);

    private void Rename(string sourcePath, string destinationPath, FileAttributes? expectedAttributes,
        FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false, bool restore = false)
    {
        var quarantineSource = expectedAttributes.HasValue;
        ArgumentNullException.ThrowIfNull(destinationPath);
        var source = LiteralPath.Parse(sourcePath, nameof(sourcePath), quarantineSource);
        var destination = LiteralPath.Parse(destinationPath, nameof(destinationPath), restore);

        // S-12: different literal roots — CrossVolume before anything is opened (nothing on the destination volume is touched).
        if (!source.Root.Equals(destination.Root, StringComparison.OrdinalIgnoreCase))
        {
            throw Error(IoErrorKind.CrossVolume, source, $"Destination '{destination.Display}' is on another volume.");
        }

        // Literal check before anything is opened: the destination walk would otherwise hold the source (FR-21) and the move
        // would be refused as Busy instead of InvalidPath.
        // Strictly inside: the same path (a case-only rename) is a rename of the source itself.
        if (!source.IsRoot && destination.Segments.Count > source.Segments.Count && destination.IsSameOrInside(source))
        {
            throw Error(IoErrorKind.InvalidPath, destination, "Destination is inside the source.");
        }

        using var sourceTarget = ChangeTarget.OpenParent(source, _forceSegmentWalk);
        using var destinationTarget = ChangeTarget.OpenParent(destination, _forceSegmentWalk, ChangeTarget.AddChildAccess);
        if (source.IsRoot)
        {
            throw Error(IoErrorKind.AccessDenied, source, "A volume root cannot be moved.");
        }

        using var handle = sourceTarget.TryOpenLast(requireEmpty ? DeleteAccess | ListAccess : DeleteAccess, Native.FileShareAll) ?? throw Error(IoErrorKind.NotFound, source);
        if (destination.IsRoot)
        {
            throw Error(IoErrorKind.AlreadyExists, destination);
        }

        if (HandleInfo.VolumeSerial(sourceTarget.Parent, source.Display) != HandleInfo.VolumeSerial(destinationTarget.Parent, destination.Display))
        {
            throw Error(IoErrorKind.CrossVolume, source, $"Destination '{destination.Display}' is on another volume.");
        }

        using (var existing = destinationTarget.TryOpenLast(Native.FileReadAttributes, Native.FileShareAll))
        {
            // Any entry (a dangling link included) — AlreadyExists, unless it is the source itself (a case-only rename).
            if (existing is not null && (quarantineSource || !IsSameObject(existing, handle)))
            {
                throw Error(IoErrorKind.AlreadyExists, destination);
            }
        }

        var attributes = HandleInfo.AttributeTag(handle, source.Display).FileAttributes;
        if (expectedAttributes is { } expected && !FileSystemEntry.SameKind((FileAttributes)attributes, expected))
        {
            throw Error(IoErrorKind.WrongEntryType, source, "Source kind changed after planning.");
        }

        bool changed;
        try
        {
            changed = expectedIdentity is not null && Identity(handle, source.Display) != expectedIdentity;
            if (requireEmpty)
            {
                if (TryList(handle, source.Display, out var children) != Win32Error.Success)
                {
                    throw Error(IoErrorKind.CheckFailed, source);
                }

                changed |= children.Count > 0;
            }
        }
        catch (SystemIoException e)
        {
            throw new SystemIoException(IoErrorKind.CheckFailed, source.Display, innerException: e);
        }

        if (changed)
        {
            throw Error(IoErrorKind.WrongEntryType, source, "Source identity changed after planning.");
        }

        var isDirectory = Has(attributes, Native.FileAttributeDirectory);
        try
        {
            Rename(handle, destinationTarget.Parent, destination.Name, replace: false, source);
        }
        catch (SystemIoException e) when (isDirectory && e.Kind == IoErrorKind.AccessDenied)
        {
            // DELETE on the source and FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY on the destination parent were granted by the opens;
            // NTFS refuses to move a directory with an open file inside as ACCESS_DENIED — the directory is in use.
            throw NativeErrorMapper.Create(IoErrorKind.Busy, source.Display, "Something inside the directory is in use.", e.NativeErrorCode);
        }
    }

    public void DeleteFile(string path) => DeleteByHandle(path, (attributes, parsed) =>
    {
        if (Has(attributes, Native.FileAttributeDirectory | Native.FileAttributeReparsePoint))
        {
            throw Error(IoErrorKind.WrongEntryType, parsed, "Not a regular file.");
        }

        if (Has(attributes, Native.FileAttributeReadOnly))
        {
            throw Error(IoErrorKind.AccessDenied, parsed, "The file is read-only.");
        }
    });

    public void DeleteEmptyDirectory(string path) => DeleteByHandle(path, (attributes, parsed) =>
    {
        if (!Has(attributes, Native.FileAttributeDirectory) || Has(attributes, Native.FileAttributeReparsePoint))
        {
            throw Error(IoErrorKind.WrongEntryType, parsed, "Not a plain directory.");
        }

        if (Has(attributes, Native.FileAttributeReadOnly))
        {
            throw Error(IoErrorKind.AccessDenied, parsed, "The directory is read-only.");
        }
    });

    public void DeleteReparsePoint(string path) => DeleteByHandle(path, (attributes, parsed) =>
    {
        if (!Has(attributes, Native.FileAttributeReparsePoint))
        {
            throw Error(IoErrorKind.WrongEntryType, parsed, "Not a reparse point.");
        }

        if (Has(attributes, Native.FileAttributeReadOnly))
        {
            throw Error(IoErrorKind.AccessDenied, parsed, "The link is read-only.");
        }
    });

    public void WriteAllBytesAtomic(string path, ReadOnlyMemory<byte> content)
    {
        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            throw Error(IoErrorKind.WrongEntryType, parsed);
        }

        var tempName = parsed.Name + ".tmp";
        var tempPath = parsed.Parent().Child(tempName);
        if (tempName.Length > LiteralPath.MaxSegmentLength || tempPath.Display.Length > LiteralPath.MaxPathLength)
        {
            throw Error(IoErrorKind.InvalidPath, tempPath);
        }

        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        using (var existing = target.TryOpenLast(DeleteAccess, Native.FileShareAll))
        {
            if (existing is not null)
            {
                var attributes = HandleInfo.AttributeTag(existing, parsed.Display).FileAttributes;
                if (Has(attributes, Native.FileAttributeDirectory | Native.FileAttributeReparsePoint))
                {
                    throw Error(IoErrorKind.WrongEntryType, parsed, "Not a regular file; the link is never written through.");
                }

                if (Has(attributes, Native.FileAttributeReadOnly))
                {
                    throw Error(IoErrorKind.AccessDenied, parsed, "The file is read-only.");
                }
            }
        }

        // ".tmp": opened as the object itself (an existing link or directory is refused by handle), others may only read it.
        using var temp = target.CreateChild(
            tempName,
            Native.FileWriteData | Native.FileReadAttributes | Native.Delete,
            Native.FileShareRead,
            Native.FileOpenIf,
            0,
            out var created);
        var tempAttributes = HandleInfo.AttributeTag(temp, tempPath.Display).FileAttributes;
        if (Has(tempAttributes, Native.FileAttributeDirectory | Native.FileAttributeReparsePoint))
        {
            throw Error(IoErrorKind.WrongEntryType, tempPath, "Not a regular file; the link is never written through.");
        }

        // A hard link shares its content with another name (possibly another program's file): never truncate or write it (BUG-M1-01).
        if (!created && HasOtherNames(temp, tempPath))
        {
            throw Error(IoErrorKind.WrongEntryType, tempPath, "A file with several hard links; it is never written through.");
        }

        try
        {
            if (!created)
            {
                var endOfFile = 0L;
                SetInformation(temp, Native.FileEndOfFileInfo, ref endOfFile, tempPath);
            }

            WriteAll(temp, content.Span, tempPath);
            Flush(temp, tempPath);
            Rename(temp, target.Parent, parsed.Name, replace: true, parsed);
        }
        catch (SystemIoException) when (created)
        {
            // Created by this call and not renamed: delete it by the same handle (best effort; the original error is reported).
            byte delete = 1;
            TrySetInformation(temp, Native.FileDispositionInfo, ref delete, out _);
            throw;
        }
    }

    public void AppendLine(string path, string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A line must not contain '\\r' or '\\n'.", nameof(line));
        }

        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            throw Error(IoErrorKind.WrongEntryType, parsed);
        }

        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        SafeFileHandle handle;
        try
        {
            handle = target.CreateChild(
                parsed.Name,
                Native.FileAppendData | Native.FileReadAttributes,
                Native.FileShareRead,
                Native.FileOpenIf,
                Native.FileNonDirectoryFile,
                out _);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.WrongEntryType)
        {
            throw Error(IoErrorKind.WrongEntryType, parsed, "A directory exists with this name.");
        }

        using (handle)
        {
            if (Has(HandleInfo.AttributeTag(handle, parsed.Display).FileAttributes, Native.FileAttributeReparsePoint))
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "A reparse point; the link is never written through.");
            }

            // A hard link shares its content with another name (possibly another program's file): never append to it (BUG-M1-01).
            if (HasOtherNames(handle, parsed))
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "A file with several hard links; it is never written through.");
            }

            // FILE_APPEND_DATA without FILE_WRITE_DATA: every write goes to the end of the file.
            WriteAll(handle, Encoding.UTF8.GetBytes(line + "\n"), parsed);
            Flush(handle, parsed);
        }
    }

    // ---- internals ----

    /// <summary>The opened file has more than one name (hard links): its content is shared with another path.</summary>
    private static bool HasOtherNames(SafeFileHandle handle, LiteralPath path) =>
        HandleInfo.Standard(handle, path.Display).NumberOfLinks > 1;

    /// <summary>True only if both handles provably refer to one object (file IDs equal); "cannot tell" is false.</summary>
    private static bool IsSameObject(SafeFileHandle a, SafeFileHandle b)
    {
        try
        {
            return HandleInfo.SameFile(HandleInfo.Id(a, string.Empty), HandleInfo.Id(b, string.Empty));
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    /// <summary>Opens the last segment with DELETE as the object itself, runs the checks on its attributes, deletes by handle.</summary>
    private void DeleteByHandle(string path, Action<uint, LiteralPath> check)
    {
        var parsed = LiteralPath.Parse(path);
        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        if (parsed.IsRoot)
        {
            var rootAttributes = HandleInfo.AttributeTag(target.Root, parsed.Display).FileAttributes;
            check(rootAttributes, parsed);
            throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be deleted.");
        }

        using var handle = target.TryOpenLast(DeleteAccess, Native.FileShareAll) ?? throw Error(IoErrorKind.NotFound, parsed);
        check(HandleInfo.AttributeTag(handle, parsed.Display).FileAttributes, parsed);
        var flags = Native.FileDispositionFlagDelete | Native.FileDispositionFlagPosixSemantics;
        if (!TrySetInformation(handle, Native.FileDispositionInfoEx, ref flags, out var error))
        {
            if (error is not (Win32Error.InvalidParameter or Win32Error.NotSupported))
            {
                throw NativeErrorMapper.Win32Exception(error, parsed.Display);
            }

            byte delete = 1;
            SetInformation(handle, Native.FileDispositionInfo, ref delete, parsed);
        }
    }

    /// <summary>Opens or creates one segment of CreateDirectory relative to <paramref name="parent"/>, checked by handle.</summary>
    private static SafeFileHandle OpenOrCreateSegment(SafeFileHandle parent, LiteralPath path, int index, bool isLast)
    {
        var name = path.Segments[index];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var status = NtFile.Open(
                parent, name, Native.FileReadAttributes, Native.FileShareRead | Native.FileShareWrite, Native.FileOpen,
                Native.FileOpenReparsePointOption, Native.ObjCaseInsensitive, out var existing, out _);
            if (status >= 0)
            {
                var attributes = HandleInfo.AttributeTag(existing!, path.Display).FileAttributes;
                if (Has(attributes, Native.FileAttributeReparsePoint))
                {
                    existing!.Dispose();
                    throw isLast
                        ? Error(IoErrorKind.WrongEntryType, path, "A reparse point exists with this name.")
                        : Error(IoErrorKind.LinkInPath, path, $"A segment is a reparse point: '{name}'.");
                }

                if (!Has(attributes, Native.FileAttributeDirectory))
                {
                    existing!.Dispose();
                    throw isLast
                        ? Error(IoErrorKind.AlreadyExists, path, "A file with this name exists.")
                        : Error(IoErrorKind.NotFound, path, $"A segment is a file: '{name}'.");
                }

                return existing!;
            }

            if (status is not (NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.NoSuchFile))
            {
                throw NativeErrorMapper.NtException(status, path.Display);
            }

            status = NtFile.Open(
                parent, name, Native.FileReadAttributes, Native.FileShareRead | Native.FileShareWrite, Native.FileCreate,
                Native.FileDirectoryFile, Native.ObjCaseInsensitive, out var created, out _);
            if (status >= 0)
            {
                return created!;
            }

            if (status != NtStatus.ObjectNameCollision)
            {
                throw NativeErrorMapper.NtException(status, path.Display);
            }

            // Created by someone else meanwhile: open it again as the object itself and check it.
        }

        throw Error(IoErrorKind.Other, path, "The directory keeps appearing and disappearing.");
    }

    /// <summary>Renames the object of <paramref name="handle"/> into <paramref name="directory"/>\<paramref name="name"/>.</summary>
    private static unsafe void Rename(SafeFileHandle handle, SafeFileHandle directory, string name, bool replace, LiteralPath errorTarget)
    {
        var addedRef = false;
        try
        {
            directory.DangerousAddRef(ref addedRef);
            // FILE_RENAME_INFORMATION(_EX): Flags/ReplaceIfExists @0 (padded to a pointer), RootDirectory @ptr,
            // FileNameLength @2*ptr, FileName @2*ptr+4 — x64: 0/8/16/20, x86: 0/4/8/12.
            // NtSetInformationFile directly: the name is relative to RootDirectory (never resolved as a DOS path string).
            var rootOffset = IntPtr.Size;
            var lengthOffset = 2 * IntPtr.Size;
            var nameOffset = lengthOffset + sizeof(uint);
            // NT requires at least the padded structure size, even for one-character slot names.
            var size = Math.Max(nameOffset + (name.Length * 2), nameOffset + sizeof(uint));
            var buffer = new byte[size + 2];
            fixed (byte* p = buffer)
            {
                *(IntPtr*)(p + rootOffset) = directory.DangerousGetHandle();
                *(uint*)(p + lengthOffset) = (uint)(name.Length * 2);
                name.AsSpan().CopyTo(new Span<char>(p + nameOffset, name.Length));
                *(uint*)p = replace ? Native.FileRenameFlagReplaceIfExists | Native.FileRenameFlagPosixSemantics : 0;
                IoStatusBlock status;
                var result = Ntdll.NtSetInformationFile(handle, &status, p, (uint)size, Native.FileRenameInformationEx);
                if (result is NtStatus.InvalidParameter or NtStatus.InvalidInfoClass or NtStatus.NotSupported)
                {
                    // Pre-1709 or a file system without the Ex class: the classic class (ReplaceIfExists is the first byte).
                    *(uint*)p = replace ? 1u : 0u;
                    result = Ntdll.NtSetInformationFile(handle, &status, p, (uint)size, Native.FileRenameInformation);
                }

                if (result < 0)
                {
                    throw NativeErrorMapper.NtException(result, errorTarget.Display);
                }
            }
        }
        finally
        {
            if (addedRef)
            {
                directory.DangerousRelease();
            }
        }
    }

    private static unsafe void WriteAll(SafeFileHandle handle, ReadOnlySpan<byte> content, LiteralPath errorTarget)
    {
        fixed (byte* p = content)
        {
            var offset = 0;
            while (offset < content.Length)
            {
                var chunk = (uint)Math.Min(content.Length - offset, 1 << 30);
                if (!Kernel32.WriteFile(handle, p + offset, chunk, out var written, IntPtr.Zero))
                {
                    throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), errorTarget.Display);
                }

                offset += (int)written;
            }
        }
    }

    private static void Flush(SafeFileHandle handle, LiteralPath errorTarget)
    {
        if (!Kernel32.FlushFileBuffers(handle))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), errorTarget.Display);
        }
    }

    private static unsafe bool TrySetInformation<T>(SafeFileHandle handle, int infoClass, ref T value, out int error)
        where T : unmanaged
    {
        fixed (T* p = &value)
        {
            if (Kernel32.SetFileInformationByHandle(handle, infoClass, p, (uint)sizeof(T)))
            {
                error = Win32Error.Success;
                return true;
            }
        }

        error = Marshal.GetLastPInvokeError();
        return false;
    }

    private static void SetInformation<T>(SafeFileHandle handle, int infoClass, ref T value, LiteralPath errorTarget)
        where T : unmanaged
    {
        if (!TrySetInformation(handle, infoClass, ref value, out var error))
        {
            throw NativeErrorMapper.Win32Exception(error, errorTarget.Display);
        }
    }
}
