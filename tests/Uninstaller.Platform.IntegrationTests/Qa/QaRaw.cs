using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// Raw Win32 helpers of the P-01 QA tests (NOT the contract under test). Callers pass only sandbox paths
/// (TestSandbox.EnsureInside); every path is used in the "\\?\" form.
/// </summary>
internal static unsafe partial class QaRaw
{
    private const uint GenericWrite = 0x4000_0000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x0200_0000;
    private const uint OpenReparsePoint = 0x0020_0000;
    private const uint FsctlSetReparsePoint = 0x0009_00A4;

    public static string Extended(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    public static void CreateHardLink(string link, string existing)
    {
        if (!CreateHardLinkW(Extended(link), Extended(existing), IntPtr.Zero))
        {
            throw new IOException($"Cannot create hard link '{link}': error {Marshal.GetLastPInvokeError()}.");
        }
    }

    /// <summary>
    /// Puts a reparse point with an arbitrary tag on an existing EMPTY directory. A non-Microsoft tag (bit 31 clear) uses the
    /// REPARSE_GUID_DATA_BUFFER layout; a Microsoft tag uses the generic REPARSE_DATA_BUFFER layout.
    /// </summary>
    /// <returns>Null on success, otherwise the reason (the OS refused).</returns>
    public static string? TrySetReparseTag(string directory, uint tag, byte[] payload)
    {
        using var handle = CreateFileW(Extended(directory), GenericWrite, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return $"Cannot open '{directory}': error {Marshal.GetLastPInvokeError()}.";
        }

        var microsoft = (tag & 0x8000_0000) != 0;
        var header = microsoft ? 8 : 24;
        var buffer = new byte[header + payload.Length];
        fixed (byte* p = buffer)
        {
            *(uint*)p = tag;
            *(ushort*)(p + 4) = (ushort)payload.Length;
            if (!microsoft)
            {
                new Guid("6f5f3c8e-0b0a-4f4e-9a55-0a1b2c3d4e5f").TryWriteBytes(buffer.AsSpan(8, 16));
            }

            payload.CopyTo(buffer, header);
            return DeviceIoControl(handle, FsctlSetReparsePoint, p, (uint)buffer.Length, null, 0, out _, IntPtr.Zero)
                ? null
                : $"FSCTL_SET_REPARSE_POINT with tag 0x{tag:X8} refused: error {Marshal.GetLastPInvokeError()}.";
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, IntPtr security);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);
}
