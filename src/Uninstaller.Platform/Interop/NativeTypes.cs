using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>Native constants used by Platform (winnt.h, ntifs.h, winioctl.h, winreg.h).</summary>
internal static class Native
{
    // ---- access rights ----
    public const uint Delete = 0x0001_0000;
    public const uint ReadControl = 0x0002_0000;
    public const uint WriteDac = 0x0004_0000;
    public const uint WriteOwner = 0x0008_0000;
    public const uint Synchronize = 0x0010_0000;
    public const uint GenericRead = 0x8000_0000;
    public const uint GenericWrite = 0x4000_0000;
    public const uint FileListDirectory = 0x0001;
    public const uint FileWriteData = 0x0002;
    public const uint FileAppendData = 0x0004;
    public const uint FileTraverse = 0x0020;
    public const uint FileAddFile = 0x0002;
    public const uint FileAddSubdirectory = 0x0004;
    public const uint FileReadAttributes = 0x0080;
    public const uint FileWriteAttributes = 0x0100;

    // ---- share modes ----
    public const uint FileShareRead = 1;
    public const uint FileShareWrite = 2;
    public const uint FileShareDelete = 4;
    public const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;

    // ---- CreateFileW ----
    public const uint OpenExisting = 3;
    public const uint FileFlagBackupSemantics = 0x0200_0000;
    public const uint FileFlagOpenReparsePoint = 0x0020_0000;

    // ---- NtCreateFile ----
    public const uint FileOpen = 1;
    public const uint FileCreate = 2;
    public const uint FileOpenIf = 3;
    public const uint FileDirectoryFile = 0x0000_0001;
    public const uint FileSynchronousIoNonAlert = 0x0000_0020;
    public const uint FileNonDirectoryFile = 0x0000_0040;
    public const uint FileOpenReparsePointOption = 0x0020_0000;
    public const uint ObjCaseInsensitive = 0x0000_0040;
    public const uint ObjDontReparse = 0x0000_1000;
    public const nuint FileCreated = 2;

    // ---- attributes and tags ----
    public const uint FileAttributeReadOnly = 0x0001;
    public const uint FileAttributeDirectory = 0x0010;
    public const uint FileAttributeNormal = 0x0080;
    public const uint FileAttributeTemporary = 0x0100;
    public const uint FileAttributeReparsePoint = 0x0400;
    public const uint FileAttributeOffline = 0x1000;

    // ---- FILE_INFO_BY_HANDLE_CLASS ----
    public const int FileBasicInfo = 0;
    public const int FileStandardInfo = 1;
    public const int FileNameInfo = 2;
    public const int FileDispositionInfo = 4;
    public const int FileEndOfFileInfo = 6;
    public const int FileAttributeTagInfo = 9;
    public const int FileFullDirectoryInfo = 14;
    public const int FileFullDirectoryRestartInfo = 15;
    public const int FileIdInfo = 18;
    public const int FileDispositionInfoEx = 21;
    public const int FileNormalizedNameInfo = 24;

    // ---- FILE_INFORMATION_CLASS (NtSetInformationFile) ----
    public const int FileRenameInformation = 10;
    public const int FileRenameInformationEx = 65;

    public const uint FileDispositionFlagDelete = 0x1;
    public const uint FileDispositionFlagPosixSemantics = 0x2;
    public const uint FileRenameFlagReplaceIfExists = 0x1;
    public const uint FileRenameFlagPosixSemantics = 0x2;

    // ---- FSCTL ----
    public const uint FsctlGetReparsePoint = 0x0009_00A8;
    public const int MaximumReparseDataBufferSize = 16 * 1024;

    // ---- registry ----
    public const int KeyQueryValue = 0x0001;
    public const int KeySetValue = 0x0002;
    public const int KeyEnumerateSubKeys = 0x0008;
    public const int KeyNotify = 0x0010;
    public const int KeyWow64_64Key = 0x0100;
    public const uint RegNotifyChangeName = 0x1;
    public const uint RegNotifyChangeLastSet = 0x4;
    public const uint RegNotifyThreadAgnostic = 0x1000_0000;
    public const int KeyDelete = 0x0001_0000;
    public const int KeyRead = 0x0002_0019;
    public const uint RegOptionOpenLink = 0x8;
    public const uint RegOpenedExistingKey = 2;
    public const uint RegLink = 6;
    public const int KeyNameInformation = 3;
    public static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x8000_0002));
    public static readonly IntPtr HkeyUsers = new(unchecked((int)0x8000_0003));

    // ---- security ----
    public const int SeFileObject = 1;
    public const uint OwnerSecurityInformation = 0x1;
    public const uint DaclSecurityInformation = 0x4;
    public const uint ProtectedDaclSecurityInformation = 0x8000_0000;

    // ---- drive types ----
    public const uint DriveRemovable = 2;
    public const uint DriveFixed = 3;
    public const uint DriveRemote = 4;
    public const uint DriveCdRom = 5;

    /// <summary>GetVolumeInformation file system flag: the volume is read-only.</summary>
    public const uint FileReadOnlyVolume = 0x0008_0000;
}

[StructLayout(LayoutKind.Sequential)]
internal struct UnicodeString
{
    public ushort Length;
    public ushort MaximumLength;
    public IntPtr Buffer;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ObjectAttributes
{
    public int Length;
    public IntPtr RootDirectory;
    public UnicodeString* ObjectName;
    public uint Attributes;
    public IntPtr SecurityDescriptor;
    public IntPtr SecurityQualityOfService;
}

[StructLayout(LayoutKind.Sequential)]
internal struct IoStatusBlock
{
    public IntPtr Status;
    public nuint Information;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FileBasicInformation
{
    public long CreationTime;
    public long LastAccessTime;
    public long LastWriteTime;
    public long ChangeTime;
    public uint FileAttributes;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FileStandardInformation
{
    public long AllocationSize;
    public long EndOfFile;
    public uint NumberOfLinks;
    public byte DeletePending;
    public byte Directory;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FileAttributeTagInformation
{
    public uint FileAttributes;
    public uint ReparseTag;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FileIdInformation
{
    public ulong VolumeSerialNumber;
    public fixed byte FileId[16];
}

/// <summary>FILETIME: two DWORDs, 4-byte aligned (unlike LARGE_INTEGER).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FileTime
{
    public uint Low;
    public uint High;

    public readonly long Value => ((long)High << 32) | Low;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Win32FileAttributeData
{
    public uint FileAttributes;
    public FileTime CreationTime;
    public FileTime LastAccessTime;
    public FileTime LastWriteTime;
    public uint FileSizeHigh;
    public uint FileSizeLow;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal unsafe struct Win32FindData
{
    public uint FileAttributes;
    public FileTime CreationTime;
    public FileTime LastAccessTime;
    public FileTime LastWriteTime;
    public uint FileSizeHigh;
    public uint FileSizeLow;
    public uint Reserved0;
    public uint Reserved1;
    public fixed char FileName[260];
    public fixed char AlternateFileName[14];
}
