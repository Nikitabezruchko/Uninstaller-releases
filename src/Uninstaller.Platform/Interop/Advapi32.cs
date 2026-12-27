using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.Interop;

/// <summary>advapi32 imports. Key deletion by name and path-based security are banned (BannedNativeApis.txt, FR-17).</summary>
internal static unsafe partial class Advapi32
{
    private const string Dll = "advapi32.dll";

    [LibraryImport("ktmw32.dll", SetLastError = true)]
    public static partial SafeFileHandle CreateTransaction(nint security, nint unit, uint options, uint isolation,
        uint flags, uint timeout, nint description);

    [LibraryImport("ktmw32.dll", SetLastError = true)]
    public static partial int CommitTransaction(SafeFileHandle transaction);

    [LibraryImport(Dll, EntryPoint = "RegOpenKeyTransactedW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyTransacted(SafeRegistryHandle key, string subKey, uint options, int desired,
        out SafeRegistryHandle result, SafeFileHandle transaction, nint extended);

    [LibraryImport(Dll, EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyEx(SafeRegistryHandle key, string? subKey, uint options, int desired, out SafeRegistryHandle result);

    [LibraryImport(Dll, EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegCreateKeyEx(
        SafeRegistryHandle key, string subKey, uint reserved, string? className, uint options, int desired,
        IntPtr securityAttributes, out SafeRegistryHandle result, out uint disposition);

    [LibraryImport(Dll, EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegQueryValueEx(SafeRegistryHandle key, string valueName, IntPtr reserved, out uint type, byte* data, ref uint dataSize);

    [LibraryImport(Dll, EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegSetValueEx(SafeRegistryHandle key, string valueName, uint reserved, uint type, byte* data, uint dataSize);

    /// <summary>Asynchronous change notification: <paramref name="eventHandle"/> is signalled once. Read-only; no change is made to the key.</summary>
    [LibraryImport(Dll, EntryPoint = "RegNotifyChangeKeyValue")]
    public static partial int RegNotifyChangeKeyValue(
        SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter, SafeHandle eventHandle, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    [LibraryImport(Dll, EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegDeleteValue(SafeRegistryHandle key, string valueName);

    [LibraryImport(Dll, EntryPoint = "RegEnumKeyExW")]
    public static partial int RegEnumKeyEx(
        SafeRegistryHandle key, uint index, char* name, ref uint nameLength, IntPtr reserved, IntPtr className,
        IntPtr classNameLength, IntPtr lastWriteTime);

    [LibraryImport(Dll, EntryPoint = "RegEnumValueW")]
    public static partial int RegEnumValue(
        SafeRegistryHandle key, uint index, char* name, ref uint nameLength, IntPtr reserved, IntPtr type, IntPtr data, IntPtr dataLength);

    /// <summary>Only the last write time (FILETIME as 64-bit ticks) is requested; every other output is null.</summary>
    [LibraryImport(Dll, EntryPoint = "RegQueryInfoKeyW")]
    public static partial int RegQueryInfoKeyLastWrite(
        SafeRegistryHandle key, IntPtr className, IntPtr classNameLength, IntPtr reserved, IntPtr subKeys, IntPtr maxSubKeyLength,
        IntPtr maxClassLength, IntPtr values, IntPtr maxValueNameLength, IntPtr maxValueLength, IntPtr securityDescriptor, out long lastWriteTime);

    [LibraryImport(Dll, EntryPoint = "SetSecurityInfo")]
    public static partial int SetSecurityInfo(
        SafeFileHandle handle, int objectType, uint securityInfo, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    /// <summary>Owner/DACL of an open object; the self-relative descriptor is freed with LocalFree.</summary>
    [LibraryImport(Dll, EntryPoint = "GetSecurityInfo")]
    public static partial int GetSecurityInfo(
        SafeFileHandle handle, int objectType, uint securityInfo, out IntPtr owner, out IntPtr group, out IntPtr dacl,
        out IntPtr sacl, out IntPtr securityDescriptor);

    [LibraryImport(Dll, EntryPoint = "GetSecurityDescriptorLength")]
    public static partial uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [LibraryImport(Dll, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [LibraryImport(Dll, EntryPoint = "GetSecurityDescriptorOwner", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSecurityDescriptorOwner(IntPtr securityDescriptor, out IntPtr owner, out int ownerDefaulted);

    [LibraryImport(Dll, EntryPoint = "GetSecurityDescriptorDacl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetSecurityDescriptorDacl(IntPtr securityDescriptor, out int daclPresent, out IntPtr dacl, out int daclDefaulted);
}
