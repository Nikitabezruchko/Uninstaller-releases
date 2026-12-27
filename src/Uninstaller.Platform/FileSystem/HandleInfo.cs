using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>Queries by an open handle: the object checked is the object opened (FR-16, FR-18).</summary>
internal static unsafe class HandleInfo
{
    public static FileAttributeTagInformation AttributeTag(SafeFileHandle handle, string target)
    {
        FileAttributeTagInformation info;
        if (!Kernel32.GetFileInformationByHandleEx(handle, Native.FileAttributeTagInfo, &info, (uint)sizeof(FileAttributeTagInformation)))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target);
        }

        return info;
    }

    public static FileBasicInformation Basic(SafeFileHandle handle, string target)
    {
        FileBasicInformation info;
        if (!Kernel32.GetFileInformationByHandleEx(handle, Native.FileBasicInfo, &info, (uint)sizeof(FileBasicInformation)))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target);
        }

        return info;
    }

    public static FileStandardInformation Standard(SafeFileHandle handle, string target)
    {
        FileStandardInformation info;
        if (!Kernel32.GetFileInformationByHandleEx(handle, Native.FileStandardInfo, &info, (uint)sizeof(FileStandardInformation)))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target);
        }

        return info;
    }

    public static FileIdInformation Id(SafeFileHandle handle, string target)
    {
        FileIdInformation info;
        if (!Kernel32.GetFileInformationByHandleEx(handle, Native.FileIdInfo, &info, (uint)sizeof(FileIdInformation)))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target);
        }

        return info;
    }

    public static bool SameFile(in FileIdInformation a, in FileIdInformation b)
    {
        if (a.VolumeSerialNumber != b.VolumeSerialNumber)
        {
            return false;
        }

        fixed (byte* pa = a.FileId)
        fixed (byte* pb = b.FileId)
        {
            return new ReadOnlySpan<byte>(pa, 16).SequenceEqual(new ReadOnlySpan<byte>(pb, 16));
        }
    }

    public static uint VolumeSerial(SafeFileHandle handle, string target)
    {
        if (!Kernel32.GetVolumeInformationByHandle(handle, null, 0, out var serial, out _, out _, null, 0))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target);
        }

        return serial;
    }

    /// <summary>Stored name of the last path component (long name, stored case), or null if the FS cannot tell.</summary>
    public static string? StoredName(SafeFileHandle handle)
    {
        var path = QueryName(handle, Native.FileNormalizedNameInfo) ?? QueryName(handle, Native.FileNameInfo);
        if (path is null)
        {
            return null;
        }

        var slash = path.LastIndexOf('\\');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>Reparse data of the object itself (opened with FILE_OPEN_REPARSE_POINT), or null if unreadable.</summary>
    public static ReparsePointInfo ReparsePoint(SafeFileHandle handle, uint tag)
    {
        var buffer = new byte[Native.MaximumReparseDataBufferSize];
        fixed (byte* p = buffer)
        {
            if (Kernel32.DeviceIoControl(handle, Native.FsctlGetReparsePoint, null, 0, p, (uint)buffer.Length, out var returned, IntPtr.Zero))
            {
                return ReparseDataParser.Parse(buffer.AsSpan(0, (int)returned));
            }
        }

        return ReparseDataParser.FromTag(tag);
    }

    public static DateTimeOffset ToTime(long fileTime) =>
        new(DateTime.FromFileTimeUtc(Math.Max(0, fileTime)), TimeSpan.Zero);

    private static string? QueryName(SafeFileHandle handle, int infoClass)
    {
        var size = 1024;
        while (size <= 128 * 1024)
        {
            var buffer = new byte[size];
            fixed (byte* p = buffer)
            {
                if (Kernel32.GetFileInformationByHandleEx(handle, infoClass, p, (uint)size))
                {
                    var length = *(uint*)p;
                    return new string((char*)(p + 4), 0, (int)(length / 2));
                }
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != Win32Error.MoreData && error != Win32Error.InsufficientBuffer)
            {
                return null;
            }

            size *= 4;
        }

        return null;
    }
}
