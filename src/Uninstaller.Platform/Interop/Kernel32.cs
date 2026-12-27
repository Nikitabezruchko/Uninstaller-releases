using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.Interop;

/// <summary>kernel32 imports. Path-based mutating functions are banned (BannedNativeApis.txt, FR-17).</summary>
internal static unsafe partial class Kernel32
{
    private const string Dll = "kernel32.dll";

    public static readonly IntPtr InvalidHandleValue = new(-1);

    [LibraryImport(Dll, EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport(Dll, EntryPoint = "GetFileAttributesExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileAttributesEx(string fileName, int infoLevel, Win32FileAttributeData* data);

    [LibraryImport(Dll, EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr FindFirstFileEx(
        string fileName, int infoLevel, Win32FindData* findData, int searchOp, IntPtr searchFilter, uint additionalFlags);

    [LibraryImport(Dll, EntryPoint = "FindClose", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(IntPtr findFile);

    [LibraryImport(Dll, EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, void* buffer, uint bufferSize);

    [LibraryImport(Dll, EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, void* buffer, uint bufferSize);

    [LibraryImport(Dll, EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, void* inBuffer, uint inBufferSize, void* outBuffer, uint outBufferSize,
        out uint bytesReturned, IntPtr overlapped);

    [LibraryImport(Dll, EntryPoint = "ReadFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle file, byte* buffer, uint bytesToRead, out uint bytesRead, IntPtr overlapped);

    [LibraryImport(Dll, EntryPoint = "WriteFile", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(SafeFileHandle file, byte* buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

    [LibraryImport(Dll, EntryPoint = "FlushFileBuffers", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle file);

    [LibraryImport(Dll, EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformationByHandle(
        SafeFileHandle file, char* volumeName, uint volumeNameSize, out uint serialNumber, out uint maxComponentLength,
        out uint fileSystemFlags, char* fileSystemName, uint fileSystemNameSize);

    [LibraryImport(Dll, EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformation(
        string rootPathName, char* volumeName, uint volumeNameSize, out uint serialNumber, out uint maxComponentLength,
        out uint fileSystemFlags, char* fileSystemName, uint fileSystemNameSize);

    [LibraryImport(Dll, EntryPoint = "ExpandEnvironmentStringsW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint ExpandEnvironmentStrings(string source, char* destination, uint size);

    [LibraryImport(Dll, EntryPoint = "GetTempPathW", SetLastError = true)]
    public static partial uint GetTempPath(uint bufferLength, char* buffer);

    [LibraryImport(Dll, EntryPoint = "FindFirstVolumeW", SetLastError = true)]
    public static partial IntPtr FindFirstVolume(char* volumeName, uint bufferLength);

    [LibraryImport(Dll, EntryPoint = "FindNextVolumeW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindNextVolume(IntPtr findVolume, char* volumeName, uint bufferLength);

    [LibraryImport(Dll, EntryPoint = "FindVolumeClose", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindVolumeClose(IntPtr findVolume);

    [LibraryImport(Dll, EntryPoint = "GetVolumePathNamesForVolumeNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathNamesForVolumeName(string volumeName, char* pathNames, uint bufferLength, out uint returnLength);

    [LibraryImport(Dll, EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint GetDriveType(string rootPathName);

    [LibraryImport(Dll, EntryPoint = "GetLogicalDrives", SetLastError = true)]
    public static partial uint GetLogicalDrives();

    [LibraryImport(Dll, EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathName(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport(Dll, EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, char* volumeName, uint bufferLength);

    [LibraryImport(Dll, EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint QueryDosDevice(string deviceName, char* targetPath, uint max);

    [LibraryImport(Dll, EntryPoint = "GetUserDefaultUILanguage")]
    public static partial ushort GetUserDefaultUILanguage();

    [LibraryImport(Dll, EntryPoint = "LCIDToLocaleName", SetLastError = true)]
    public static partial int LCIDToLocaleName(uint locale, char* name, int nameLength, uint flags);
}
