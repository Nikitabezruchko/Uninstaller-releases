using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;
using Win32RegistryHive = Microsoft.Win32.RegistryHive;
using Win32RegistryKey = Microsoft.Win32.RegistryKey;
using Win32RegistryView = Microsoft.Win32.RegistryView;

namespace Uninstaller.Platform.IntegrationTests.Registry;

/// <summary>
/// Read-only OS truth for the WOW64 redirector (P-02 review R1-1): the kernel name ("\REGISTRY\MACHINE\...") of the key the OS
/// actually opens for an HKLM subkey in the 32-bit view. Nothing is changed.
/// </summary>
internal static unsafe partial class RegistryKernelNames
{
    private const int KeyNameInformation = 3;

    /// <summary>Kernel name of HKLM\subKey opened with KEY_WOW64_32KEY, or null if it does not exist or cannot be opened.</summary>
    public static string? OfHklm32(string subKey)
    {
        try
        {
            using var root = Win32RegistryKey.OpenBaseKey(Win32RegistryHive.LocalMachine, Win32RegistryView.Registry32);
            using var key = root.OpenSubKey(subKey);
            return key is null ? null : Query(key.Handle);
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Query(SafeRegistryHandle handle)
    {
        var buffer = new byte[4096];
        fixed (byte* p = buffer)
        {
            var status = NtQueryKey(handle, KeyNameInformation, p, (uint)buffer.Length, out _);
            if (status < 0)
            {
                throw new InvalidOperationException($"NtQueryKey failed: 0x{status:X8}.");
            }

            // KEY_NAME_INFORMATION: ULONG NameLength (bytes); WCHAR Name[].
            return new string((char*)(p + 4), 0, (int)(*(uint*)p / 2));
        }
    }

    [LibraryImport("ntdll.dll", EntryPoint = "NtQueryKey")]
    private static partial int NtQueryKey(SafeRegistryHandle key, int informationClass, void* information, uint length, out uint resultLength);
}
