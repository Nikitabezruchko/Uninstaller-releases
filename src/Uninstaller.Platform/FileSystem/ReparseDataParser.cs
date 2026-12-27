using System.Buffers.Binary;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.FileSystem;

/// <summary>REPARSE_DATA_BUFFER → <see cref="ReparsePointInfo"/>. Pure; data only, the target is never followed.</summary>
internal static class ReparseDataParser
{
    private const uint SymlinkFlagRelative = 1;
    private const string NtPrefix = @"\??\";

    public static ReparsePointInfo Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
        {
            return new ReparsePointInfo(ReparsePointKind.Other, 0, null);
        }

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        return tag switch
        {
            ReparsePointInfo.MountPointTag => ParseMountPoint(data, tag),
            ReparsePointInfo.SymbolicLinkTag => ParseSymbolicLink(data, tag),
            _ => new ReparsePointInfo(ReparsePointKind.Other, tag, null),
        };
    }

    /// <summary>Kind by tag alone, target unknown (reparse data unreadable).</summary>
    public static ReparsePointInfo FromTag(uint tag) => tag switch
    {
        ReparsePointInfo.MountPointTag => new ReparsePointInfo(ReparsePointKind.Junction, tag, null),
        ReparsePointInfo.SymbolicLinkTag => new ReparsePointInfo(ReparsePointKind.SymbolicLink, tag, null),
        _ => new ReparsePointInfo(ReparsePointKind.Other, tag, null),
    };

    private static ReparsePointInfo ParseMountPoint(ReadOnlySpan<byte> data, uint tag)
    {
        var name = SubstituteName(data, headerSize: 16);
        if (name is null)
        {
            return FromTag(tag);
        }

        if (name.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return new ReparsePointInfo(ReparsePointKind.MountPoint, tag, @"\\?\" + name[NtPrefix.Length..]);
        }

        return new ReparsePointInfo(ReparsePointKind.Junction, tag, StripNtPrefix(name));
    }

    private static ReparsePointInfo ParseSymbolicLink(ReadOnlySpan<byte> data, uint tag)
    {
        var name = SubstituteName(data, headerSize: 20);
        if (name is null || data.Length < 20)
        {
            return FromTag(tag);
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        return new ReparsePointInfo(ReparsePointKind.SymbolicLink, tag, (flags & SymlinkFlagRelative) != 0 ? name : StripNtPrefix(name));
    }

    /// <summary>SubstituteName from the PathBuffer that starts at <paramref name="headerSize"/>; null if malformed.</summary>
    private static string? SubstituteName(ReadOnlySpan<byte> data, int headerSize)
    {
        if (data.Length < headerSize)
        {
            return null;
        }

        int offset = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        var start = headerSize + offset;
        if (length % 2 != 0 || start + length > data.Length || length == 0)
        {
            return null;
        }

        var chars = new char[length / 2];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(data[(start + (i * 2))..]);
        }

        return new string(chars);
    }

    private static string StripNtPrefix(string name)
    {
        if (!name.StartsWith(NtPrefix, StringComparison.Ordinal))
        {
            return name;
        }

        var rest = name[NtPrefix.Length..];
        return rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + rest[4..] : rest;
    }
}
