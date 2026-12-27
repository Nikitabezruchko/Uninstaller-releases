using System.Globalization;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>One pair of PendingFileRenameOperations, normalised: no "\??\" prefix and no leading '!' (replace-existing flag).
/// A null destination is the "delete at boot" form.</summary>
public sealed record PendingRenamePair(string Source, string? Destination);

/// <summary>
/// F-053 (ADR-014): READS the Windows queue of delayed renames. Never writes it (the only writer is Windows itself, through
/// <see cref="IPendingFileRenames"/>). "No entry" and "cannot tell" differ: an unreadable value is an exception, never an empty queue.
/// </summary>
public sealed class PendingRenameQueue(IRegistry registry)
{
    internal const string Key = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    internal const string ValueName = "PendingFileRenameOperations";
    private const string NtPrefix = @"\??\";

    /// <summary>Absent value = empty queue. Wrong type, an odd count of strings, an unreadable value = SystemIoException(Other).</summary>
    public IReadOnlyList<PendingRenamePair> Read()
    {
        var value = registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, Key, ValueName);
        if (value is null)
        {
            return [];
        }

        if (value is not RegistryMultiStringValue multi || multi.Values.Length % 2 != 0)
        {
            throw new SystemIoException(IoErrorKind.Other, ValueName, "The queue of delayed renames has an unexpected form.");
        }

        var pairs = new List<PendingRenamePair>(multi.Values.Length / 2);
        for (var i = 0; i < multi.Values.Length; i += 2)
        {
            var destination = multi.Values[i + 1];
            if (destination.StartsWith('!'))
            {
                destination = destination[1..];
            }

            pairs.Add(new PendingRenamePair(Strip(multi.Values[i]), destination.Length == 0 ? null : Strip(destination)));
        }

        return pairs;
    }

    /// <summary>The exact pair (case-insensitive, whole paths — not a substring).</summary>
    public bool Contains(string source, string slot) => Read().Any(p => Same(p.Source, source) && p.Destination is { } d && Same(d, slot));

    /// <summary>Any pair that names the path as a source or a destination.</summary>
    public bool Mentions(string path) => Mentions(Read(), path);

    internal static bool Mentions(IReadOnlyList<PendingRenamePair> pairs, string path) =>
        pairs.Any(p => Same(p.Source, path) || (p.Destination is { } d && Same(d, path)));

    internal static bool Contains(IReadOnlyList<PendingRenamePair> pairs, string source, string slot) =>
        pairs.Any(p => Same(p.Source, source) && p.Destination is { } d && Same(d, slot));

    internal static string Format(string path) => NtPrefix + path;

    private static string Strip(string path) => path.StartsWith(NtPrefix, StringComparison.Ordinal) ? path[NtPrefix.Length..] : path;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The marker of a delayed-rename item in <c>Planned.Data</c> (intent, identity, boot time at the request).</summary>
internal static class PendingMarker
{
    public const string Flag = "pending";

    /// <summary>P-77: the removal ran with the file quarantine switched off - once the move is proved, the item is erased.</summary>
    public const string Erase = "erase";
    private const string Boot = "boot";
    private const string Volume = "vol";
    private const string FileId = "fid";

    /// <summary>A reboot is recognised only when the boot time moved by more than this (the value is derived from the tick count).</summary>
    public static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(1);

    public static Dictionary<string, string> Create(DateTimeOffset boot, FileObjectIdentity identity) => new()
    {
        [Flag] = "1",
        [Boot] = boot.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        [Volume] = identity.VolumeSerialNumber.ToString("x16", CultureInfo.InvariantCulture),
        [FileId] = identity.FileId.ToString("x32", CultureInfo.InvariantCulture),
    };

    public static bool IsEraseMarked(QuarantineItem item) => IsMarked(item) && item.Data.TryGetValue(Erase, out var erase) && erase == "1";

    private const string Length = "len";
    private const string Written = "mtime";

    /// <summary>P-77: what the file looked like when its erasing was asked for.</summary>
    public static void Stamp(IDictionary<string, string> data, FileSystemEntry entry)
    {
        data[Length] = entry.Length.ToString(CultureInfo.InvariantCulture);
        data[Written] = entry.LastWriteTimeUtc.UtcTicks.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>P-77: size and last write time are the recorded ones (a rename keeps both). Missing or unreadable = false.</summary>
    public static bool SameContent(QuarantineItem item, FileSystemEntry? entry) =>
        entry is { IsDirectory: false, IsReparsePoint: false }
        && item.Data.TryGetValue(Length, out var length) && length == entry.Length.ToString(CultureInfo.InvariantCulture)
        && item.Data.TryGetValue(Written, out var written) && written == entry.LastWriteTimeUtc.UtcTicks.ToString(CultureInfo.InvariantCulture);

    public static bool IsMarked(QuarantineItem item) => item.Data.TryGetValue(Flag, out var flag) && flag == "1";

    public static bool TryRead(QuarantineItem item, out DateTimeOffset boot, out ulong volume, out UInt128 fileId)
    {
        boot = default;
        volume = 0;
        fileId = 0;
        if (!IsMarked(item) || !item.Data.TryGetValue(Boot, out var b) || !item.Data.TryGetValue(Volume, out var v)
            || !item.Data.TryGetValue(FileId, out var f)
            || !long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            || !ulong.TryParse(v, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out volume)
            || !UInt128.TryParse(f, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out fileId))
        {
            return false;
        }

        try
        {
            boot = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static bool Matches(FileObjectIdentity? identity, ulong volume, UInt128 fileId) =>
        identity is not null && identity.VolumeSerialNumber == volume && identity.FileId == fileId;
}
