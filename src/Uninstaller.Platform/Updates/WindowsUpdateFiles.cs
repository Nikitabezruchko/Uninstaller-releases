using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Updates;

/// <summary>ADR-016 p.5: handle-relative opens (no link in the path), streams only over the opened handle.</summary>
public sealed class WindowsUpdateFiles : IUpdateFiles
{
    private const int BufferSize = 81920;

    public Stream CreateNew(string path)
    {
        var parsed = LiteralPath.Parse(path);
        using var target = ChangeTarget.OpenParent(parsed, forceSegmentWalk: false);
        var handle = target.CreateChild(
            parsed.Name, Native.GenericWrite | Native.FileReadAttributes, Native.FileShareRead, Native.FileCreate,
            Native.FileNonDirectoryFile, out _);
        return Wrap(handle, FileAccess.Write);
    }

    public IPinnedFile OpenPinned(string path)
    {
        var parsed = LiteralPath.Parse(path);
        using var target = ChangeTarget.OpenParent(parsed, forceSegmentWalk: false);
        var handle = target.TryOpenLast(Native.GenericRead | Native.FileReadAttributes, Native.FileShareRead)
            ?? throw NativeErrorMapper.Create(IoErrorKind.NotFound, parsed.Display, null);
        try
        {
            var attributes = HandleInfo.AttributeTag(handle, parsed.Display).FileAttributes;
            if ((attributes & (Native.FileAttributeDirectory | Native.FileAttributeReparsePoint)) != 0
                || HandleInfo.Standard(handle, parsed.Display).NumberOfLinks > 1)
            {
                throw NativeErrorMapper.Create(IoErrorKind.WrongEntryType, parsed.Display, "Not a regular file with one name.");
            }

            return new PinnedFile(Wrap(handle, FileAccess.Read));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FileStream Wrap(SafeFileHandle handle, FileAccess access)
    {
        try
        {
            return new FileStream(handle, access, BufferSize, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private sealed class PinnedFile(Stream content) : IPinnedFile
    {
        public Stream Content => content;

        public void Dispose() => content.Dispose();
    }
}
