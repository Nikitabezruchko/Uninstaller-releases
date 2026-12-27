using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.Interop;

/// <summary>ntdll imports: handle-relative opens (OBJ_DONT_REPARSE) and key deletion by handle.</summary>
internal static unsafe partial class Ntdll
{
    private const string Dll = "ntdll.dll";

    [LibraryImport(Dll, EntryPoint = "NtSetSecurityObject")]
    public static partial int NtSetSecurityObject(SafeFileHandle handle, uint information, IntPtr descriptor);

    [LibraryImport(Dll, EntryPoint = "NtCreateFile")]
    public static partial int NtCreateFile(
        out IntPtr fileHandle, uint desiredAccess, ObjectAttributes* objectAttributes, IoStatusBlock* ioStatusBlock,
        long* allocationSize, uint fileAttributes, uint shareAccess, uint createDisposition, uint createOptions,
        void* eaBuffer, uint eaLength);

    [LibraryImport(Dll, EntryPoint = "RtlNtStatusToDosError")]
    public static partial int RtlNtStatusToDosError(int status);

    [LibraryImport(Dll, EntryPoint = "NtDeleteKey")]
    public static partial int NtDeleteKey(SafeRegistryHandle keyHandle);

    [LibraryImport(Dll, EntryPoint = "NtQueryKey")]
    public static partial int NtQueryKey(SafeRegistryHandle keyHandle, int keyInformationClass, void* keyInformation, uint length, out uint resultLength);

    [LibraryImport(Dll, EntryPoint = "NtSetInformationFile")]
    public static partial int NtSetInformationFile(SafeFileHandle fileHandle, IoStatusBlock* ioStatusBlock, void* fileInformation, uint length, int fileInformationClass);
}
