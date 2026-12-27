using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

internal sealed class RegistryBackupReader(ISystemEnvironment environment)
{
    internal RegistryItemInfo? Parse(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind is not (QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue)
            || item.Slot is not { } slot || !QuarantineLayout.IsValidSlot(slot)
            || !slot.StartsWith(QuarantineLayout.SlotFolder(QuarantineSlotKind.Registry) + "\\", StringComparison.Ordinal)
            || (item.Kind == QuarantineItemKind.RegistryValue) != (item.ValueName is not null)
            || (item.ValueName is not null && !RegistrySnapshotReader.IsRepresentable(item.ValueName))
            || !IsOnSystemVolume(item.RootPath)
            || RegistryItemData.TryDecode(item.Data) is not { } info
            || !item.Source.Equals(RegistryItemData.Source(info.Hive, info.PhysicalSubKey), StringComparison.Ordinal))
        {
            return null;
        }

        return info.Hive == RegistryHive.CurrentUser && !string.Equals(info.Sid, environment.CurrentUserSid, StringComparison.OrdinalIgnoreCase)
            ? null
            : info;
    }

    private bool IsOnSystemVolume(string rootPath)
    {
        var drive = environment.GetKnownFolder(KnownFolder.SystemDrive);
        if (drive is null)
        {
            return false;
        }

        var volume = QuarantineLayout.VolumeRootOf(drive.Length == 2 ? drive + "\\" : drive);
        return QuarantineLayout.IsOnVolume(rootPath, volume);
    }

    /// <summary>The copy in the slot if it reads as a .reg of exactly this item; null otherwise (missing, unreadable, other key).</summary>
    internal static RegistrySnapshot? ReadCopy(QuarantineItem item, RegistryItemInfo info, IFileSystem files)
    {
        var slotPath = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);
        if (files.GetQuarantineSource(slotPath) is not { IsReparsePoint: false, IsDirectory: false })
        {
            return null;
        }

        byte[] content;
        try
        {
            content = files.ReadAllBytes(slotPath);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }

        // A truncated export ending exactly at a key boundary is still syntactically valid.
        if (content.LongLength != item.SizeBytes)
        {
            return null;
        }

        var copy = RegFileReader.TryRead(content, out _);
        if (copy is null || copy.Hive != info.Hive || !copy.RootPhysicalSubKey.Equals(info.PhysicalSubKey, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (item.Kind == QuarantineItemKind.RegistryValue
            && (copy.Keys.Count != 1 || copy.Keys[0].Values.Count != 1 || !copy.Keys[0].Values[0].Name.Equals(item.ValueName, StringComparison.Ordinal)))
        {
            return null;
        }

        return copy;
    }
}
