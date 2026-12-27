namespace Uninstaller.Platform.Interop;

/// <summary>NTSTATUS codes used by Platform.</summary>
internal static class NtStatus
{
    public const int Success = 0;
    public const int BufferOverflow = unchecked((int)0x8000_0005);
    public const int NoMoreFiles = unchecked((int)0x8000_0006);
    public const int InvalidParameter = unchecked((int)0xC000_000D);
    public const int InvalidInfoClass = unchecked((int)0xC000_0003);
    public const int NotSupported = unchecked((int)0xC000_00BB);
    public const int NoSuchFile = unchecked((int)0xC000_000F);
    public const int AccessDenied = unchecked((int)0xC000_0022);
    public const int BufferTooSmall = unchecked((int)0xC000_0023);
    public const int ObjectNameInvalid = unchecked((int)0xC000_0033);
    public const int ObjectNameNotFound = unchecked((int)0xC000_0034);
    public const int ObjectNameCollision = unchecked((int)0xC000_0035);
    public const int ObjectPathNotFound = unchecked((int)0xC000_003A);
    public const int ObjectPathSyntaxBad = unchecked((int)0xC000_003B);
    public const int SharingViolation = unchecked((int)0xC000_0043);
    public const int FileLockConflict = unchecked((int)0xC000_0054);
    public const int DeletePending = unchecked((int)0xC000_0056);
    public const int InvalidOwner = unchecked((int)0xC000_005A);
    public const int PrivilegeNotHeld = unchecked((int)0xC000_0061);
    public const int FileIsADirectory = unchecked((int)0xC000_00BA);
    public const int NotSameDevice = unchecked((int)0xC000_00D4);
    public const int DirectoryNotEmpty = unchecked((int)0xC000_0101);
    public const int NotADirectory = unchecked((int)0xC000_0103);
    public const int NameTooLong = unchecked((int)0xC000_0106);
    public const int CannotDelete = unchecked((int)0xC000_0121);
    public const int KeyDeleted = unchecked((int)0xC000_017C);
    public const int UserMappedFile = unchecked((int)0xC000_0243);
    public const int ReparsePointEncountered = unchecked((int)0xC000_050B);
    public const int DiskFull = unchecked((int)0xC000_007F);
}

/// <summary>Win32 error codes used by Platform.</summary>
internal static class Win32Error
{
    public const int Success = 0;
    public const int FileNotFound = 2;
    public const int PathNotFound = 3;
    public const int AccessDenied = 5;
    public const int InvalidDrive = 15;
    public const int NotSameDevice = 17;
    public const int NoMoreFiles = 18;
    public const int SharingViolation = 32;
    public const int LockViolation = 33;
    public const int BadNetPath = 53;
    public const int BadNetName = 67;
    public const int FileExists = 80;
    public const int InvalidParameter = 87;
    public const int InsufficientBuffer = 122;
    public const int InvalidName = 123;
    public const int DirNotEmpty = 145;
    public const int BadPathName = 161;
    public const int AlreadyExists = 183;
    public const int FilenameExcedRange = 206;
    public const int MoreData = 234;
    public const int NoMoreItems = 259;
    public const int Directory = 267;
    public const int DeletePending = 303;
    public const int NotSupported = 50;
    public const int KeyDeleted = 1018;
    public const int UserMappedFile = 1224;
    public const int InvalidOwner = 1307;
    public const int PrivilegeNotHeld = 1314;
    public const int ReparsePointEncountered = 4395;
    public const int HandleDiskFull = 39;
    public const int DiskFull = 112;
}
