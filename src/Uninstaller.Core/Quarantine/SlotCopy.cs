using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Removal;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// The copy of a service, a task or a firewall rule: ONE file in a slot of the record (F-050, F-051, F-052). The manifest is not trusted:
/// an item is used only when it is exactly what the removal writes, and a copy only when it reads as what was written. Only reads.
/// </summary>
internal static class SlotCopy
{
    /// <summary>Null when the content is not a copy of the known schema.</summary>
    internal delegate T? Decoder<out T>(ReadOnlySpan<byte> content) where T : class;

    /// <summary>The kind, a slot in the folder of this kind, the part on the system volume, a name.</summary>
    internal static bool IsOurItem(QuarantineItem item, QuarantineItemKind kind, ISystemEnvironment environment) =>
        item.Kind == kind && item.Slot is { } slot && QuarantineLayout.IsValidSlot(slot)
        && QuarantineLayout.SlotKindOf(kind) is { } folder
        && slot.StartsWith(QuarantineLayout.SlotFolder(folder) + "\\", StringComparison.Ordinal)
        && item.ValueName is null && !string.IsNullOrWhiteSpace(item.Source) && IsOnSystemVolume(item.RootPath, environment);

    internal static bool IsOnSystemVolume(string rootPath, ISystemEnvironment environment)
    {
        var drive = environment.GetKnownFolder(KnownFolder.SystemDrive);
        return drive is not null && QuarantineLayout.IsOnVolume(rootPath, QuarantineLayout.VolumeRootOf(drive.Length == 2 ? drive + "\\" : drive));
    }

    internal static string PathOf(QuarantineItem item) => QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);

    /// <summary>The content of the slot if it is a plain file of the recorded size (a truncated copy may still read as a valid one); null otherwise.</summary>
    internal static byte[]? ReadBytes(QuarantineItem item, IFileSystem files)
    {
        var path = PathOf(item);
        if (files.GetQuarantineSource(path) is not { IsReparsePoint: false, IsDirectory: false })
        {
            return null;
        }

        byte[] content;
        try
        {
            content = files.ReadAllBytes(path);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }

        return content.LongLength == item.SizeBytes ? content : null;
    }

    /// <summary>The copy in the slot if it reads as exactly what was written (size, schema); null otherwise.</summary>
    internal static T? Read<T>(QuarantineItem item, IFileSystem files, Decoder<T> decode) where T : class =>
        ReadBytes(item, files) is { } content ? decode(content) : null;

    /// <summary>
    /// The start of every restore, before anything is written: the item is ours, its slot is there, the copy reads as it was written and
    /// is the object of the intent. Null = <paramref name="copy"/> may be used; otherwise the answer of the restore.
    /// </summary>
    internal static RestoreOutcome? Open<T>(QuarantineItem item, QuarantineItemKind kind, QuarantineStore store, Decoder<T> decode, Func<T, bool> isOfItem, out T copy)
        where T : class
    {
        copy = null!;
        if (!IsOurItem(item, kind, store.Environment))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata");
        }

        try
        {
            if (store.Files.GetQuarantineSource(PathOf(item)) is null)
            {
                return new(RestoreStatus.Missing, "MissingSlot");
            }

            if (Read(item, store.Files, decode) is not { } read)
            {
                return new(RestoreStatus.Corrupt, "InvalidExport");
            }

            copy = read;
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            return new(RestoreStatus.Corrupt, "UnsafeSlot");
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Corrupt, "InvalidExport");
        }

        return isOfItem(copy) ? null : new(RestoreStatus.Corrupt, "InvalidMetadata");
    }
}
