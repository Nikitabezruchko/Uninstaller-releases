using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>
/// <see cref="IFileSystem"/> on NT handles (F-003). Stateless; thread-safe. Paths are literal (FR-20): validated by
/// <see cref="LiteralPath"/> before any OS call, passed to the OS only in the "\\?\" form or relative to a handle.
/// Mutations go through <see cref="ChangeTarget"/> only (FR-15–FR-18, FR-21).
/// </summary>
public sealed partial class WindowsFileSystem : IFileSystem
{
    private const FileAttributes SettableAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private readonly bool _forceSegmentWalk;

    public WindowsFileSystem()
        : this(forceSegmentWalk: false)
    {
    }

    /// <summary>Tests only: forceSegmentWalk = always use the FR-21 fallback for mutating operations.</summary>
    internal WindowsFileSystem(bool forceSegmentWalk)
    {
        _forceSegmentWalk = forceSegmentWalk;
    }

    /// <summary>Opens an existing path by its "\\?\" form: intermediate links resolved by the OS, the last segment not followed.</summary>
    /// <returns>Null if the path does not exist (or a parent is a file); Win32 error in <paramref name="error"/> otherwise.</returns>
    /// <summary>
    /// Extended paths this long are refused by the Win32 path conversion (the "\\?\" form of a 32 763+ character path does not
    /// fit its limit, BUG-003-01); such entries are opened relative to the volume root handle instead (same semantics: the OS
    /// resolves the intermediate segments, the last one is opened as itself).
    /// </summary>
    private const int RelativeOpenThreshold = 32_000;

    private static bool NeedsRelativeOpen(LiteralPath path) => !path.IsRoot && path.Win32Extended.Length >= RelativeOpenThreshold;

    private static SafeFileHandle? TryOpenQuery(LiteralPath path, uint access, out int error)
    {
        if (NeedsRelativeOpen(path))
        {
            return TryOpenQueryRelative(path, access, out error);
        }

        var handle = Kernel32.CreateFile(
            path.Win32Extended,
            access,
            Native.FileShareAll,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.FileFlagBackupSemantics | Native.FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            error = Win32Error.Success;
            return handle;
        }

        error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        return null;
    }

    private static SafeFileHandle? TryOpenQueryRelative(LiteralPath path, uint access, out int error)
    {
        using var root = Kernel32.CreateFile(
            path.RootWin32Extended,
            Native.FileTraverse | Native.FileReadAttributes,
            Native.FileShareAll,
            IntPtr.Zero,
            Native.OpenExisting,
            Native.FileFlagBackupSemantics,
            IntPtr.Zero);
        if (root.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }

        var status = NtFile.Open(
            root, string.Join('\\', path.Segments), access, Native.FileShareAll, Native.FileOpen, Native.FileOpenReparsePointOption,
            Native.ObjCaseInsensitive, out var handle, out _);
        error = status >= 0 ? Win32Error.Success : Ntdll.RtlNtStatusToDosError(status);
        return status >= 0 ? handle : null;
    }

    /// <summary>"Does not exist" for a query: missing entry or path, a file used as a directory, an unreachable network path.</summary>
    private static bool IsMissing(int error) =>
        NativeErrorMapper.FromWin32(error) == IoErrorKind.NotFound || error == Win32Error.Directory;

    private static FileSystemEntry Describe(SafeFileHandle handle, string path, string name, IoErrorKind? contentError = null)
    {
        var basic = HandleInfo.Basic(handle, path);
        var tag = HandleInfo.AttributeTag(handle, path);
        var isDirectory = (basic.FileAttributes & Native.FileAttributeDirectory) != 0;
        var isReparse = (basic.FileAttributes & Native.FileAttributeReparsePoint) != 0;
        var length = isDirectory || isReparse ? 0 : HandleInfo.Standard(handle, path).EndOfFile;
        return new FileSystemEntry(
            path,
            name,
            isDirectory,
            ToAttributes(basic.FileAttributes),
            length,
            HandleInfo.ToTime(basic.CreationTime),
            HandleInfo.ToTime(basic.LastWriteTime),
            isReparse ? HandleInfo.ReparsePoint(handle, tag.ReparseTag) : null,
            contentError);
    }

    private static FileAttributes ToAttributes(uint attributes) =>
        attributes == 0 ? FileAttributes.Normal : (FileAttributes)attributes;

    private static bool Has(uint attributes, uint flag) => (attributes & flag) != 0;

    private static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;

    private static SystemIoException Error(IoErrorKind kind, LiteralPath path, string? message = null) =>
        NativeErrorMapper.Create(kind, path.Display, message);
}
