using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Errors;

/// <summary>The single NTSTATUS / Win32 → <see cref="IoErrorKind"/> table (FR-7). Unknown codes are Other.</summary>
internal static class NativeErrorMapper
{
    public static IoErrorKind FromNtStatus(int status) => status switch
    {
        NtStatus.ObjectNameNotFound or NtStatus.ObjectPathNotFound or NtStatus.NoSuchFile or NtStatus.KeyDeleted => IoErrorKind.NotFound,
        NtStatus.AccessDenied or NtStatus.CannotDelete or NtStatus.PrivilegeNotHeld or NtStatus.InvalidOwner => IoErrorKind.AccessDenied,
        NtStatus.SharingViolation or NtStatus.FileLockConflict or NtStatus.UserMappedFile or NtStatus.DeletePending => IoErrorKind.Busy,
        NtStatus.ObjectNameInvalid or NtStatus.ObjectPathSyntaxBad or NtStatus.NameTooLong => IoErrorKind.InvalidPath,
        NtStatus.ObjectNameCollision => IoErrorKind.AlreadyExists,
        NtStatus.DirectoryNotEmpty => IoErrorKind.DirectoryNotEmpty,
        NtStatus.NotSameDevice => IoErrorKind.CrossVolume,
        NtStatus.FileIsADirectory or NtStatus.NotADirectory => IoErrorKind.WrongEntryType,
        NtStatus.ReparsePointEncountered => IoErrorKind.LinkInPath,
        NtStatus.DiskFull => IoErrorKind.DiskFull,
        _ => IoErrorKind.Other,
    };

    public static IoErrorKind FromWin32(int error) => error switch
    {
        Win32Error.FileNotFound or Win32Error.PathNotFound or Win32Error.InvalidDrive or Win32Error.BadNetPath
            or Win32Error.BadNetName or Win32Error.KeyDeleted => IoErrorKind.NotFound,
        Win32Error.AccessDenied or Win32Error.InvalidOwner or Win32Error.PrivilegeNotHeld => IoErrorKind.AccessDenied,
        Win32Error.SharingViolation or Win32Error.LockViolation or Win32Error.UserMappedFile or Win32Error.DeletePending => IoErrorKind.Busy,
        Win32Error.InvalidName or Win32Error.BadPathName or Win32Error.FilenameExcedRange => IoErrorKind.InvalidPath,
        Win32Error.FileExists or Win32Error.AlreadyExists => IoErrorKind.AlreadyExists,
        Win32Error.DirNotEmpty => IoErrorKind.DirectoryNotEmpty,
        Win32Error.NotSameDevice => IoErrorKind.CrossVolume,
        Win32Error.Directory => IoErrorKind.WrongEntryType,
        Win32Error.ReparsePointEncountered => IoErrorKind.LinkInPath,
        Win32Error.DiskFull or Win32Error.HandleDiskFull => IoErrorKind.DiskFull,
        _ => IoErrorKind.Other,
    };

    /// <summary>Exception for an NTSTATUS; NativeErrorCode is the Win32 code (RtlNtStatusToDosError).</summary>
    public static SystemIoException NtException(int status, string target, string? message = null) =>
        Create(FromNtStatus(status), target, message, Ntdll.RtlNtStatusToDosError(status));

    public static SystemIoException Win32Exception(int error, string target, string? message = null) =>
        Create(FromWin32(error), target, message, error);

    /// <summary>Exception with an explicit category (e.g. the NOT_A_DIRECTORY of an intermediate segment is NotFound).</summary>
    public static SystemIoException Create(IoErrorKind kind, string target, string? message = null, int? nativeErrorCode = null) =>
        new(kind, target, message ?? $"{kind}: {target}" + (nativeErrorCode is { } code ? $" (error {code})" : string.Empty), nativeErrorCode);
}
