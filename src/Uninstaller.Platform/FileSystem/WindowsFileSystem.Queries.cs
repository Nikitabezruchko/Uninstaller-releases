using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>Queries (FR-19): intermediate segments resolved by the OS, the last segment never followed.</summary>
public sealed partial class WindowsFileSystem
{
    private const int DirectoryBufferSize = 64 * 1024;
    private const uint ListAccess = Native.FileListDirectory | Native.FileReadAttributes | Native.Synchronize;

    public FileSystemEntry? GetQuarantineSource(string path)
    {
        var parsed = LiteralPath.Parse(path, quarantineSource: true);
        try
        {
            using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
            using var handle = target.TryOpenLast(Native.FileReadAttributes, Native.FileShareAll);
            return handle is null ? null : Describe(handle, parsed.Display, parsed.Name);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }
    }

    public FileObjectIdentity? GetQuarantineSourceIdentity(string path)
    {
        var parsed = LiteralPath.Parse(path, quarantineSource: true);
        try
        {
            using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
            using var handle = target.TryOpenLast(Native.FileReadAttributes, Native.FileShareAll);
            return handle is null ? null : Identity(handle, parsed.Display);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }
    }

    public IReadOnlyList<FileSystemEntry> ListQuarantineSource(string path)
    {
        var parsed = LiteralPath.Parse(path, quarantineSource: true);
        using var target = ChangeTarget.OpenParent(parsed, _forceSegmentWalk);
        using var handle = target.TryOpenLast(ListAccess, Native.FileShareAll)
            ?? throw Error(IoErrorKind.NotFound, parsed);
        var tag = HandleInfo.AttributeTag(handle, parsed.Display);
        if (!Has(tag.FileAttributes, Native.FileAttributeDirectory) || Has(tag.FileAttributes, Native.FileAttributeReparsePoint))
        {
            throw Error(IoErrorKind.WrongEntryType, parsed);
        }

        var error = TryList(handle, parsed.Display, out var children);
        return error == Win32Error.Success ? children : throw NativeErrorMapper.Win32Exception(error, parsed.Display);
    }

    public bool Exists(string path)
    {
        var parsed = LiteralPath.Parse(path);
        if (NeedsRelativeOpen(parsed))
        {
            using var handle = TryOpenQuery(parsed, Native.FileReadAttributes, out var openError);
            return handle is not null
                || (IsMissing(openError) ? false : throw NativeErrorMapper.Win32Exception(openError, parsed.Display));
        }

        unsafe
        {
            Win32FileAttributeData data;
            if (Kernel32.GetFileAttributesEx(parsed.Win32Extended, 0, &data))
            {
                return true;
            }
        }

        var error = Marshal.GetLastPInvokeError();
        if (IsMissing(error))
        {
            return false;
        }

        if (error == Win32Error.SharingViolation && !parsed.IsRoot)
        {
            return FindEntry(parsed, out var findError) is not null
                || (IsMissing(findError) ? false : throw NativeErrorMapper.Win32Exception(findError, parsed.Display));
        }

        throw NativeErrorMapper.Win32Exception(error, parsed.Display);
    }

    public FileSystemEntry? GetEntry(string path)
    {
        var parsed = LiteralPath.Parse(path);
        using var handle = TryOpenQuery(parsed, Native.FileReadAttributes, out var error);
        if (handle is null)
        {
            if (IsMissing(error))
            {
                return null;
            }

            if (error is Win32Error.AccessDenied or Win32Error.SharingViolation && !parsed.IsRoot)
            {
                var found = FindEntry(parsed, out var findError);
                if (found is not null)
                {
                    return found;
                }

                if (IsMissing(findError))
                {
                    return null;
                }
            }

            throw NativeErrorMapper.Win32Exception(error, parsed.Display);
        }

        if (parsed.IsRoot)
        {
            return Describe(handle, parsed.Root, parsed.Root);
        }

        var name = HandleInfo.StoredName(handle) ?? parsed.Name;
        return Describe(handle, Join(parsed.Parent().Display, name), name);
    }

    public IReadOnlyList<FileSystemEntry> EnumerateDirectory(string path)
    {
        var parsed = LiteralPath.Parse(path);
        using var handle = OpenListable(parsed, out var display);
        var error = TryList(handle, display, out var children);
        return error == Win32Error.Success ? children : throw NativeErrorMapper.Win32Exception(error, parsed.Display);
    }

    public IEnumerable<FileSystemEntry> EnumerateRecursive(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        LiteralPath? parsed = null;
        SystemIoException? deferred = null;
        try
        {
            // A malformed path (ArgumentException) surfaces at the call site.
            parsed = LiteralPath.Parse(path);
        }
        catch (SystemIoException e)
        {
            // InvalidPath is an error on path itself: thrown on the first MoveNext, as the contract says.
            deferred = e;
        }

        return Walk(parsed, deferred);
    }

    public string? TryGetLongPath(string path)
    {
        var parsed = LiteralPath.Parse(path);
        if (parsed.IsRoot)
        {
            return Exists(parsed.Root) ? parsed.Root : null;
        }

        // Every prefix is looked up as the entry itself: its stored long name (8.3 aliases expanded, stored case).
        var names = new List<string>(parsed.Segments.Count);
        for (var i = 1; i <= parsed.Segments.Count; i++)
        {
            var prefix = parsed.Root + string.Join('\\', parsed.Segments.Take(i));
            var found = FindName(LiteralPath.Parse(prefix), out var error);
            if (found is null)
            {
                return IsMissing(error) ? null : throw NativeErrorMapper.Win32Exception(error, parsed.Display);
            }

            names.Add(found);
        }

        return parsed.Root + string.Join('\\', names);
    }

    private static SystemIoException TooLarge(LiteralPath path) =>
        Error(IoErrorKind.Other, path, $"The file is larger than {Array.MaxLength} bytes and cannot be read into memory.");

    private SafeFileHandle OpenRegularFile(LiteralPath parsed)
    {
        var handle = TryOpenQuery(parsed, Native.GenericRead, out var error)
            ?? throw (IsMissing(error)
                ? NativeErrorMapper.Create(IoErrorKind.NotFound, parsed.Display, null, error)
                : NativeErrorMapper.Win32Exception(error, parsed.Display));
        try
        {
            var tag = HandleInfo.AttributeTag(handle, parsed.Display);
            if (Has(tag.FileAttributes, Native.FileAttributeDirectory | Native.FileAttributeReparsePoint))
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a regular file.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public unsafe void ReadChunks(string path, Func<ReadOnlyMemory<byte>, bool> consume)
    {
        var parsed = LiteralPath.Parse(path);
        using var handle = OpenRegularFile(parsed);
        var buffer = new byte[65536];
        while (true)
        {
            uint read;
            fixed (byte* p = buffer)
            {
                if (!Kernel32.ReadFile(handle, p, (uint)buffer.Length, out read, IntPtr.Zero))
                {
                    throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), parsed.Display);
                }
            }

            if (read == 0 || !consume(buffer.AsMemory(0, (int)read))) return;
        }
    }

    public byte[] ReadAllBytes(string path)
    {
        var parsed = LiteralPath.Parse(path);
        using var handle = OpenRegularFile(parsed);

        var length = HandleInfo.Standard(handle, parsed.Display).EndOfFile;
        if (length > Array.MaxLength)
        {
            throw TooLarge(parsed);
        }

        var buffer = new byte[Math.Max(0, length)];
        var total = 0;
        while (true)
        {
            if (total == buffer.Length)
            {
                // The file grew since the size was read: keep reading until the end (never past what an array can hold).
                if (buffer.Length == Array.MaxLength)
                {
                    throw TooLarge(parsed);
                }

                Array.Resize(ref buffer, (int)Math.Min(Array.MaxLength, Math.Max(4096L, buffer.Length * 2L)));
            }

            uint read;
            unsafe
            {
                fixed (byte* p = buffer)
                {
                    if (!Kernel32.ReadFile(handle, p + total, (uint)(buffer.Length - total), out read, IntPtr.Zero))
                    {
                        throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), parsed.Display);
                    }
                }
            }

            if (read == 0)
            {
                break;
            }

            total += (int)read;
        }

        return total == buffer.Length ? buffer : buffer[..total];
    }

    public EntrySecurity? GetEntrySecurity(string path)
    {
        var parsed = LiteralPath.Parse(path);

        // The entry itself (FILE_FLAG_OPEN_REPARSE_POINT): a link describes the link, never its target.
        using var handle = TryOpenQuery(parsed, Native.ReadControl | Native.FileReadAttributes, out var error);
        if (handle is null)
        {
            return IsMissing(error) ? null : throw NativeErrorMapper.Win32Exception(error, parsed.Display);
        }

        var (owner, onlyAdministrators, daclProtected, onlyTrusted) = ProtectedDirectoryAcl.Describe(handle, parsed.Display);
        var links = HandleInfo.Standard(handle, parsed.Display).NumberOfLinks;
        return new EntrySecurity(owner, (int)Math.Min(links, int.MaxValue), onlyAdministrators, daclProtected, onlyTrusted);
    }

    public unsafe FileObjectIdentity? GetObjectIdentity(string path)
    {
        var parsed = LiteralPath.Parse(path);

        // The entry itself (FILE_FLAG_OPEN_REPARSE_POINT): a link is identified as the link, never as its target.
        using var handle = TryOpenQuery(parsed, Native.FileReadAttributes, out var error);
        if (handle is null)
        {
            return IsMissing(error) ? null : throw NativeErrorMapper.Win32Exception(error, parsed.Display);
        }

        return Identity(handle, parsed.Display);
    }

    private static unsafe FileObjectIdentity Identity(SafeFileHandle handle, string path)
    {
        var id = HandleInfo.Id(handle, path);
        var links = HandleInfo.Standard(handle, path).NumberOfLinks;
        var bytes = new ReadOnlySpan<byte>(id.FileId, 16);
        var fileId = new UInt128(
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes));
        return new FileObjectIdentity(id.VolumeSerialNumber, fileId, (int)Math.Min(links, int.MaxValue));
    }

    /// <summary>Opens a plain directory for listing; display = input parent + stored name.</summary>
    private static SafeFileHandle OpenListable(LiteralPath parsed, out string display)
    {
        var handle = TryOpenQuery(parsed, ListAccess, out var error)
            ?? throw (IsMissing(error)
                ? NativeErrorMapper.Create(IoErrorKind.NotFound, parsed.Display, null, error)
                : NativeErrorMapper.Win32Exception(error, parsed.Display));
        try
        {
            var tag = HandleInfo.AttributeTag(handle, parsed.Display);
            if (!Has(tag.FileAttributes, Native.FileAttributeDirectory) || Has(tag.FileAttributes, Native.FileAttributeReparsePoint))
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a plain directory.");
            }

            display = parsed.IsRoot ? parsed.Root : Join(parsed.Parent().Display, HandleInfo.StoredName(handle) ?? parsed.Name);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Lists the children of an open directory (no "."/".."), ordered by name; Win32 error or 0.</summary>
    private static unsafe int TryList(SafeFileHandle directory, string display, out List<FileSystemEntry> children)
    {
        children = [];
        var buffer = ArrayPool<byte>.Shared.Rent(DirectoryBufferSize); // one search lists thousands of folders
        try
        {
            var infoClass = Native.FileFullDirectoryRestartInfo;
            fixed (byte* start = buffer)
            {
                while (true)
                {
                    if (!Kernel32.GetFileInformationByHandleEx(directory, infoClass, start, DirectoryBufferSize))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error == Win32Error.NoMoreFiles)
                        {
                            break;
                        }

                        return error;
                    }

                    infoClass = Native.FileFullDirectoryInfo;
                    var offset = 0;
                    while (true)
                    {
                        var entry = start + offset;
                        var nameLength = *(uint*)(entry + 60);
                        var name = new string((char*)(entry + 68), 0, (int)(nameLength / 2));
                        if (name is not "." and not "..")
                        {
                            children.Add(FromDirectoryInfo(directory, entry, name, Join(display, name)));
                        }

                        var next = *(uint*)entry;
                        if (next == 0)
                        {
                            break;
                        }

                        offset += (int)next;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        children.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return Win32Error.Success;
    }

    /// <summary>FILE_FULL_DIR_INFO → entry; a link's target is read by a handle opened relative to the directory.</summary>
    private static unsafe FileSystemEntry FromDirectoryInfo(SafeFileHandle directory, byte* entry, string name, string path)
    {
        var creation = *(long*)(entry + 8);
        var lastWrite = *(long*)(entry + 24);
        var endOfFile = *(long*)(entry + 40);
        var attributes = *(uint*)(entry + 56);
        var eaSize = *(uint*)(entry + 64);
        var isDirectory = Has(attributes, Native.FileAttributeDirectory);
        ReparsePointInfo? reparse = null;
        if (Has(attributes, Native.FileAttributeReparsePoint))
        {
            // For a reparse point EaSize carries the tag. The link itself is opened (never followed) to read its target.
            reparse = ReparseDataParser.FromTag(eaSize);
            var status = NtFile.Open(
                directory, name, Native.FileReadAttributes, Native.FileShareAll, Native.FileOpen,
                Native.FileOpenReparsePointOption, Native.ObjCaseInsensitive, out var link, out _);
            if (status >= 0)
            {
                using (link)
                {
                    reparse = HandleInfo.ReparsePoint(link!, eaSize);
                }
            }
        }

        return new FileSystemEntry(
            path,
            name,
            isDirectory,
            ToAttributes(attributes),
            isDirectory || reparse is not null ? 0 : endOfFile,
            HandleInfo.ToTime(creation),
            HandleInfo.ToTime(lastWrite),
            reparse);
    }

    private IEnumerable<FileSystemEntry> Walk(LiteralPath? parsed, SystemIoException? deferred)
    {
        if (deferred is not null)
        {
            throw deferred;
        }

        var stack = new Stack<(SafeFileHandle Handle, List<FileSystemEntry> Children, int Index)>();
        try
        {
            var root = OpenListable(parsed!, out var display);
            stack.Push((root, [], 0));
            var error = TryList(root, display, out var rootChildren);
            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, parsed!.Display);
            }

            stack.Pop();
            stack.Push((root, rootChildren, 0));
            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame.Index >= frame.Children.Count)
                {
                    frame.Handle.Dispose();
                    continue;
                }

                var child = frame.Children[frame.Index];
                stack.Push((frame.Handle, frame.Children, frame.Index + 1));
                if (!child.IsDirectory || child.IsReparsePoint)
                {
                    // Files and every reparse point: yielded once, never descended into (FR-4, S-13).
                    yield return child;
                    continue;
                }

                var (handle, grandChildren, contentError) = OpenChildDirectory(frame.Handle, child);
                if (handle is null)
                {
                    yield return child with { ContentError = contentError };
                    continue;
                }

                stack.Push((handle, grandChildren!, 0));
                yield return child;
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Handle.Dispose();
            }
        }
    }

    /// <summary>
    /// Opens a listed subdirectory relative to its parent's handle as the object itself and lists it; a directory that became a
    /// link after the listing is not descended into (ContentError Other).
    /// </summary>
    private static (SafeFileHandle? Handle, List<FileSystemEntry>? Children, IoErrorKind? Error) OpenChildDirectory(
        SafeFileHandle parent, FileSystemEntry child)
    {
        var status = NtFile.Open(
            parent, child.Name, ListAccess, Native.FileShareAll, Native.FileOpen, Native.FileOpenReparsePointOption,
            Native.ObjCaseInsensitive, out var handle, out _);
        if (status < 0)
        {
            return (null, null, NativeErrorMapper.FromNtStatus(status));
        }

        try
        {
            var tag = HandleInfo.AttributeTag(handle!, child.Path);
            if (Has(tag.FileAttributes, Native.FileAttributeReparsePoint) || !Has(tag.FileAttributes, Native.FileAttributeDirectory))
            {
                handle!.Dispose();
                return (null, null, IoErrorKind.Other);
            }

            var error = TryList(handle!, child.Path, out var children);
            if (error != Win32Error.Success)
            {
                handle!.Dispose();
                return (null, null, NativeErrorMapper.FromWin32(error));
            }

            return (handle, children, null);
        }
        catch (SystemIoException e)
        {
            handle!.Dispose();
            return (null, null, e.Kind);
        }
    }

    /// <summary>FindFirstFileExW fallback (entry opened elsewhere without sharing, or not openable): the link target is unknown.</summary>
    private static unsafe FileSystemEntry? FindEntry(LiteralPath parsed, out int error)
    {
        Win32FindData data;
        var find = Kernel32.FindFirstFileEx(parsed.Win32Extended, 1, &data, 0, IntPtr.Zero, 0);
        if (find == Kernel32.InvalidHandleValue)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }

        Kernel32.FindClose(find);
        error = Win32Error.Success;
        var name = new string(data.FileName);
        var isDirectory = Has(data.FileAttributes, Native.FileAttributeDirectory);
        var reparse = Has(data.FileAttributes, Native.FileAttributeReparsePoint) ? ReparseDataParser.FromTag(data.Reserved0) : null;
        var length = isDirectory || reparse is not null ? 0 : ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
        return new FileSystemEntry(
            Join(parsed.Parent().Display, name),
            name,
            isDirectory,
            ToAttributes(data.FileAttributes),
            length,
            HandleInfo.ToTime(data.CreationTime.Value),
            HandleInfo.ToTime(data.LastWriteTime.Value),
            reparse);
    }

    /// <summary>Stored name of the entry (the entry itself), or null with the Win32 error.</summary>
    private static unsafe string? FindName(LiteralPath path, out int error)
    {
        if (NeedsRelativeOpen(path))
        {
            // Too long for FindFirstFileEx: the stored (normalized) name by a handle of the entry itself.
            using var handle = TryOpenQuery(path, Native.FileReadAttributes, out error);
            return handle is null ? null : HandleInfo.StoredName(handle) ?? path.Name;
        }

        Win32FindData data;
        var find = Kernel32.FindFirstFileEx(path.Win32Extended, 1, &data, 0, IntPtr.Zero, 0);
        if (find == Kernel32.InvalidHandleValue)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }

        Kernel32.FindClose(find);
        error = Win32Error.Success;
        return new string(data.FileName);
    }
}
