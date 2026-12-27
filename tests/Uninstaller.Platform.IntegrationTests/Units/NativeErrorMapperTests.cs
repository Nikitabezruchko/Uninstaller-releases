using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.IntegrationTests.Units;

/// <summary>F-003 FR-7: every row of the NTSTATUS / Win32 → IoErrorKind table; unknown → Other.</summary>
public sealed class NativeErrorMapperTests
{
    [Theory]
    [InlineData(NtStatus.ObjectNameNotFound, IoErrorKind.NotFound)]
    [InlineData(NtStatus.ObjectPathNotFound, IoErrorKind.NotFound)]
    [InlineData(NtStatus.NoSuchFile, IoErrorKind.NotFound)]
    [InlineData(NtStatus.KeyDeleted, IoErrorKind.NotFound)]
    [InlineData(NtStatus.AccessDenied, IoErrorKind.AccessDenied)]
    [InlineData(NtStatus.CannotDelete, IoErrorKind.AccessDenied)]
    [InlineData(NtStatus.PrivilegeNotHeld, IoErrorKind.AccessDenied)]
    [InlineData(NtStatus.SharingViolation, IoErrorKind.Busy)]
    [InlineData(NtStatus.FileLockConflict, IoErrorKind.Busy)]
    [InlineData(NtStatus.UserMappedFile, IoErrorKind.Busy)]
    [InlineData(NtStatus.DeletePending, IoErrorKind.Busy)]
    [InlineData(NtStatus.ObjectNameInvalid, IoErrorKind.InvalidPath)]
    [InlineData(NtStatus.ObjectPathSyntaxBad, IoErrorKind.InvalidPath)]
    [InlineData(NtStatus.NameTooLong, IoErrorKind.InvalidPath)]
    [InlineData(NtStatus.ObjectNameCollision, IoErrorKind.AlreadyExists)]
    [InlineData(NtStatus.DirectoryNotEmpty, IoErrorKind.DirectoryNotEmpty)]
    [InlineData(NtStatus.NotSameDevice, IoErrorKind.CrossVolume)]
    [InlineData(NtStatus.FileIsADirectory, IoErrorKind.WrongEntryType)]
    [InlineData(NtStatus.NotADirectory, IoErrorKind.WrongEntryType)]
    [InlineData(NtStatus.ReparsePointEncountered, IoErrorKind.LinkInPath)]
    [InlineData(NtStatus.InvalidParameter, IoErrorKind.Other)]
    [InlineData(unchecked((int)0xC0DE_0001), IoErrorKind.Other)]
    public void FromNtStatus_Table(int status, IoErrorKind expected) => Assert.Equal(expected, NativeErrorMapper.FromNtStatus(status));

    [Theory]
    [InlineData(Win32Error.FileNotFound, IoErrorKind.NotFound)]
    [InlineData(Win32Error.PathNotFound, IoErrorKind.NotFound)]
    [InlineData(Win32Error.InvalidDrive, IoErrorKind.NotFound)]
    [InlineData(Win32Error.BadNetPath, IoErrorKind.NotFound)]
    [InlineData(Win32Error.BadNetName, IoErrorKind.NotFound)]
    [InlineData(Win32Error.KeyDeleted, IoErrorKind.NotFound)]
    [InlineData(Win32Error.AccessDenied, IoErrorKind.AccessDenied)]
    [InlineData(Win32Error.InvalidOwner, IoErrorKind.AccessDenied)]
    [InlineData(Win32Error.PrivilegeNotHeld, IoErrorKind.AccessDenied)]
    [InlineData(Win32Error.SharingViolation, IoErrorKind.Busy)]
    [InlineData(Win32Error.LockViolation, IoErrorKind.Busy)]
    [InlineData(Win32Error.UserMappedFile, IoErrorKind.Busy)]
    [InlineData(Win32Error.DeletePending, IoErrorKind.Busy)]
    [InlineData(Win32Error.InvalidName, IoErrorKind.InvalidPath)]
    [InlineData(Win32Error.BadPathName, IoErrorKind.InvalidPath)]
    [InlineData(Win32Error.FilenameExcedRange, IoErrorKind.InvalidPath)]
    [InlineData(Win32Error.FileExists, IoErrorKind.AlreadyExists)]
    [InlineData(Win32Error.AlreadyExists, IoErrorKind.AlreadyExists)]
    [InlineData(Win32Error.DirNotEmpty, IoErrorKind.DirectoryNotEmpty)]
    [InlineData(Win32Error.NotSameDevice, IoErrorKind.CrossVolume)]
    [InlineData(Win32Error.Directory, IoErrorKind.WrongEntryType)]
    [InlineData(Win32Error.ReparsePointEncountered, IoErrorKind.LinkInPath)]
    [InlineData(Win32Error.InvalidParameter, IoErrorKind.Other)]
    [InlineData(999_999, IoErrorKind.Other)]
    public void FromWin32_Table(int error, IoErrorKind expected) => Assert.Equal(expected, NativeErrorMapper.FromWin32(error));

    [Fact]
    public void NtException_CarriesTargetKindAndWin32Code()
    {
        var e = NativeErrorMapper.NtException(NtStatus.SharingViolation, @"C:\x");

        Assert.Equal(IoErrorKind.Busy, e.Kind);
        Assert.Equal(@"C:\x", e.Target);
        Assert.Equal(Win32Error.SharingViolation, e.NativeErrorCode);
    }
}
