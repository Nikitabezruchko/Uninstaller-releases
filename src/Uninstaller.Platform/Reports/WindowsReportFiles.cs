using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Reports;

/// <summary>
/// F-094: the two file operations of a report, both asked for by the user. Unlike the system primitives (S-13), links are
/// followed: a screenshot or the desktop may live in a cloud folder. Nothing is ever replaced or deleted (CREATE_NEW only).
/// </summary>
public sealed class WindowsReportFiles : IReportFiles
{
    private const uint CreateNew = 1;
    private const int MaxSuffix = 100;

    public byte[]? Read(string path, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!System.IO.Path.IsPathFullyQualified(path))
        {
            return null;
        }

        using var handle = Kernel32.CreateFile(
            path, Native.GenericRead, Native.FileShareRead | Native.FileShareWrite, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek || stream.Length > maxBytes)
            {
                return null;
            }

            var content = new byte[stream.Length];
            stream.ReadExactly(content);
            return content;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public string SaveNew(string folder, string name, ReadOnlyMemory<byte> content)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(name);
        for (var suffix = 1; suffix <= MaxSuffix; suffix++)
        {
            var path = System.IO.Path.Join(folder, suffix == 1 ? name + ".zip" : $"{name}-{suffix}.zip");
            var handle = Kernel32.CreateFile(path, Native.GenericWrite, 0, IntPtr.Zero, CreateNew, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                if (NativeErrorMapper.Win32Exception(error, path) is { Kind: IoErrorKind.AlreadyExists })
                {
                    continue;
                }

                throw NativeErrorMapper.Win32Exception(error, path);
            }

            Write(handle, path, content);
            return path;
        }

        throw new SystemIoException(IoErrorKind.AlreadyExists, folder, "No free file name.");
    }

    private static void Write(SafeFileHandle handle, string path, ReadOnlyMemory<byte> content)
    {
        try
        {
            using var stream = new FileStream(handle, FileAccess.Write);
            stream.Write(content.Span);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException e)
        {
            throw new SystemIoException(IoErrorKind.Other, path, e.Message);
        }
        finally
        {
            handle.Dispose();
        }
    }
}
