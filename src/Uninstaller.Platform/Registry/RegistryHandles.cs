using Microsoft.Win32.SafeHandles;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Registry;

/// <summary>Operations on an open key handle (no name resolution).</summary>
internal static unsafe class RegistryHandles
{
    public const string SymbolicLinkValueName = "SymbolicLinkValue";

    /// <summary>Raw SymbolicLinkValue if the key itself is a link (a REG_LINK value of that name), else null.</summary>
    public static string? ReadLinkTarget(SafeRegistryHandle key, string display)
    {
        var data = QueryValue(key, SymbolicLinkValueName, out var type, display);
        if (data is null || type != Native.RegLink)
        {
            return null;
        }

        var text = new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(data.AsSpan(0, data.Length & ~1)));
        return text.TrimEnd('\0');
    }

    /// <summary>Value bytes, or null if the value does not exist.</summary>
    public static byte[]? QueryValue(SafeRegistryHandle key, string name, out uint type, string display)
    {
        Span<byte> buffer = stackalloc byte[256];
        while (true)
        {
            var length = (uint)buffer.Length;
            int error;
            fixed (byte* p = buffer)
            {
                error = Advapi32.RegQueryValueEx(key, name, IntPtr.Zero, out type, p, ref length);
            }

            switch (error)
            {
                case Win32Error.Success:
                    return buffer[..(int)length].ToArray();
                case Win32Error.FileNotFound:
                    return null;
                case Win32Error.MoreData:
                    buffer = new byte[Math.Max(length, (uint)buffer.Length * 2)];
                    continue;
                default:
                    throw NativeErrorMapper.Win32Exception(error, display);
            }
        }
    }

    public static List<string> SubKeyNames(SafeRegistryHandle key, string display)
    {
        var names = new List<string>();
        var buffer = new char[256];
        for (var index = 0u; ; index++)
        {
            var length = (uint)buffer.Length;
            int error;
            fixed (char* p = buffer)
            {
                error = Advapi32.RegEnumKeyEx(key, index, p, ref length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (error == Win32Error.NoMoreItems)
            {
                return names;
            }

            if (error == Win32Error.MoreData)
            {
                buffer = new char[buffer.Length * 4];
                index--;
                continue;
            }

            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            names.Add(new string(buffer, 0, (int)length));
        }
    }

    public static List<string> ValueNames(SafeRegistryHandle key, string display)
    {
        var names = new List<string>();
        var buffer = new char[256]; // a name may have 16 383 characters, but nearly all are short and this runs for tens of thousands of keys
        for (var index = 0u; ; index++)
        {
            var length = (uint)buffer.Length;
            int error;
            fixed (char* p = buffer)
            {
                error = Advapi32.RegEnumValue(key, index, p, ref length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }

            if (error == Win32Error.NoMoreItems)
            {
                return names;
            }

            if (error == Win32Error.MoreData && buffer.Length < 65_536)
            {
                buffer = new char[buffer.Length * 4];
                index--;
                continue;
            }

            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            names.Add(new string(buffer, 0, (int)length));
        }
    }

    /// <summary>Full kernel name of the key ("\REGISTRY\MACHINE\SOFTWARE\..."), or null.</summary>
    public static string? KernelName(SafeRegistryHandle key)
    {
        Span<byte> buffer = stackalloc byte[1024];
        while (buffer.Length <= 128 * 1024)
        {
            fixed (byte* p = buffer)
            {
                var status = Ntdll.NtQueryKey(key, Native.KeyNameInformation, p, (uint)buffer.Length, out var needed);
                if (status >= 0)
                {
                    var length = *(uint*)p;
                    return new string((char*)(p + 4), 0, (int)(length / 2));
                }

                if (status is not (NtStatus.BufferOverflow or NtStatus.BufferTooSmall))
                {
                    return null;
                }

                buffer = new byte[Math.Max(needed, (uint)buffer.Length * 2)];
            }
        }

        return null;
    }

    public static void DeleteByHandle(SafeRegistryHandle key, string display)
    {
        var status = Ntdll.NtDeleteKey(key);
        if (status < 0)
        {
            throw NativeErrorMapper.NtException(status, display);
        }
    }
}
