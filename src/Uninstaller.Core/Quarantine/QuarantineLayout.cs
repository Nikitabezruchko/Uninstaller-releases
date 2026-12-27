using System.Globalization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Quarantine;

/// <summary>Names and paths of the quarantine layout on a volume (ADR-004 p.1, p.2).</summary>
internal static class QuarantineLayout
{
    public const string RootFolderName = AppSettings.DefaultQuarantineFolderName;
    public const string MarkerFileName = QuarantineMarker.FileName;
    public const string ManifestFileName = "manifest.jsonl";

    public static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;

    /// <summary>"X:\" of a drive path; the UNC share root "\\s\sh\" otherwise; the path itself if neither.</summary>
    public static string VolumeRootOf(string path)
    {
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            return char.ToUpperInvariant(path[0]) + @":\";
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = path[2..].Split('\\');
            return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}\" : path;
        }

        return path;
    }

    public static string SlotFolder(QuarantineSlotKind kind) => kind switch
    {
        QuarantineSlotKind.Files => "files",
        QuarantineSlotKind.Registry => "registry",
        QuarantineSlotKind.Services => "services",
        QuarantineSlotKind.Tasks => "tasks",
        QuarantineSlotKind.Firewall => "firewall",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Undefined slot kind."),
    };

    /// <summary>The slot folder an item of this kind lives in; null for an unknown kind.</summary>
    public static QuarantineSlotKind? SlotKindOf(QuarantineItemKind kind) => kind switch
    {
        QuarantineItemKind.File or QuarantineItemKind.Directory or QuarantineItemKind.Link => QuarantineSlotKind.Files,
        QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue => QuarantineSlotKind.Registry,
        QuarantineItemKind.Service => QuarantineSlotKind.Services,
        QuarantineItemKind.ScheduledTask => QuarantineSlotKind.Tasks,
        QuarantineItemKind.FirewallRule => QuarantineSlotKind.Firewall,
        _ => null,
    };

    /// <summary>"files\3", "registry\3.reg", ... — relative to the record folder; length does not depend on the source (FR-9).</summary>
    public static string SlotName(QuarantineSlotKind kind, int number)
    {
        var name = number.ToString(CultureInfo.InvariantCulture);
        var extension = kind switch
        {
            QuarantineSlotKind.Registry => ".reg",
            QuarantineSlotKind.Services or QuarantineSlotKind.Firewall => ".json",
            QuarantineSlotKind.Tasks => ".xml",
            _ => string.Empty,
        };
        return SlotFolder(kind) + "\\" + name + extension;
    }

    /// <summary>
    /// A slot as <see cref="SlotName"/> makes it: "&lt;kind folder&gt;\&lt;n&gt;&lt;extension of the kind&gt;", n a positive number
    /// without leading zeros. Anything else from a manifest (absolute, "..", other folders) is not a slot (review R1-3).
    /// </summary>
    public static bool IsValidSlot(string slot)
    {
        var slash = slot.IndexOf('\\', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return false;
        }

        var folder = slot[..slash];
        foreach (var kind in Enum.GetValues<QuarantineSlotKind>())
        {
            if (!SlotFolder(kind).Equals(folder, StringComparison.Ordinal))
            {
                continue;
            }

            var name = slot[(slash + 1)..];
            var number = name.IndexOf('.', StringComparison.Ordinal) is var dot and >= 0 ? name[..dot] : name;
            return number.Length is > 0 and <= 9 && number[0] != '0' && number.All(char.IsAsciiDigit)
                   && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                   && SlotName(kind, n).Equals(slot, StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>A local drive path ("X:\…") on the volume whose root is <paramref name="volumeRoot"/>.</summary>
    public static bool IsOnVolume(string path, string volumeRoot) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && VolumeRootOf(path).Equals(volumeRoot, StringComparison.OrdinalIgnoreCase);

    /// <summary>A record folder (FR-14): a plain directory named by a GUID v7 in the "D" form.</summary>
    public static bool IsRecordFolder(FileSystemEntry entry, out Guid operationId)
    {
        operationId = Guid.Empty;
        return entry is { IsDirectory: true, IsReparsePoint: false }
               && Guid.TryParseExact(entry.Name, "D", out operationId)
               && operationId.Version == 7;
    }

    public static bool IsFileSystemKind(QuarantineItemKind kind) =>
        kind is QuarantineItemKind.File or QuarantineItemKind.Directory or QuarantineItemKind.Link;

    /// <summary>The record folder of a manifest path ("…\&lt;op&gt;\manifest.jsonl" → "…\&lt;op&gt;").</summary>
    public static string RecordFolderOf(string manifestPath) => manifestPath[..manifestPath.LastIndexOf('\\')];

    /// <summary>Serial number as the volume ID of the manifest: 16 hex digits.</summary>
    public static string VolumeId(ulong serial) => serial.ToString("X16", CultureInfo.InvariantCulture);
}
