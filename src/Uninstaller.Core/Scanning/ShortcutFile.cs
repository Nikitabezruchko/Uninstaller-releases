using System.Buffers.Binary;
using System.Text;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-035 FR-2: the stored launch path of a .lnk, read from its bytes (MS-SHLLINK, the LinkInfo block). Nothing is resolved, searched
/// or updated and nothing is launched — unlike the shell's IShellLink, which may look for a replacement of a missing target.
/// <see cref="ReadTarget"/> never looks at icon, name, arguments and working folder: they prove nothing about an owner. Any doubt (no LinkInfo, a network path,
/// a damaged structure, a non-ASCII ANSI path without the Unicode copy) yields null.
/// </summary>
internal static class ShortcutFile
{
    /// <summary>A real shortcut is a few KB; a bigger file is not read (FR-5).</summary>
    public const long MaxLength = 1 << 20;

    private const int HeaderSize = 0x4C;
    private const uint HasLinkTargetIdList = 1;
    private const uint HasLinkInfo = 2;
    private const uint VolumeIdAndLocalBasePath = 1;

    // The shell then ignores LinkInfo (ForceNoLinkInfo) or launches through Windows Installer (HasDarwinID): the stored path is not what runs.
    private const uint ForceNoLinkInfo = 0x100;
    private const uint HasDarwinId = 0x1000;

    private static readonly byte[] Clsid = [0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    /// <summary>F-093: name, relative path, working folder, arguments and icon — signs that a folder is USED, never that something belongs to
    /// a program. Empty when the structure cannot be followed.</summary>
    public static IReadOnlyList<string> ReadStrings(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize)
        {
            return [];
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        long offset = HeaderSize;
        if ((flags & HasLinkTargetIdList) != 0)
        {
            offset += bytes.Length < offset + 2 ? bytes.Length : 2 + BinaryPrimitives.ReadUInt16LittleEndian(bytes[(int)offset..]);
        }

        if ((flags & HasLinkInfo) != 0)
        {
            offset += bytes.Length < offset + 4 ? bytes.Length : BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)offset..]);
        }

        var result = new List<string>();
        var unicode = (flags & 0x80) != 0;
        for (uint flag = 4; flag <= 0x40; flag <<= 1)
        {
            if ((flags & flag) == 0)
            {
                continue;
            }

            if (offset + 2 > bytes.Length)
            {
                break;
            }

            var length = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(int)offset..]) * (unicode ? 2 : 1);
            offset += 2;
            if (offset + length > bytes.Length)
            {
                break;
            }

            var text = bytes.Slice((int)offset, length);
            result.Add(unicode ? Encoding.Unicode.GetString(text) : Encoding.Latin1.GetString(text));
            offset += length;
        }

        return result;
    }

    private const uint PropertyStoreBlock = 0xA0000009;
    private const uint PropertyStorageVersion = 0x53505331; // "1SPS"
    private const uint AppUserModelIdProperty = 5;
    private const ushort UnicodeString = 0x1F; // VT_LPWSTR
    private const ushort BinaryString = 0x08; // VT_BSTR (Inno Setup)
    private static readonly Guid AppUserModelFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    /// <summary>P-96: System.AppUserModel.ID from the property store of the extra data (MS-SHLLINK 2.5.7, MS-PROPSTORE), or null.</summary>
    public static string? ReadAppUserModelId(ReadOnlySpan<byte> bytes) => TryReadAppUserModelId(bytes, out var id) ? id : null;

    /// <summary>False - the shortcut is not understood (any overrun, an unfinished structure, a value of another type, two different
    /// values, or no shortcut header at all): it may carry any ID. True with a null <paramref name="id"/> - it carries none.</summary>
    public static bool TryReadAppUserModelId(ReadOnlySpan<byte> bytes, out string? id)
    {
        id = null;
        if (bytes.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != HeaderSize || !bytes.Slice(4, 16).SequenceEqual(Clsid))
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        var rest = bytes[HeaderSize..];
        if ((flags & HasLinkTargetIdList) != 0
            && (rest.Length < 2 || !Skip(ref rest, 2L + BinaryPrimitives.ReadUInt16LittleEndian(rest))))
        {
            return false;
        }

        if ((flags & HasLinkInfo) != 0 && (rest.Length < 4 || !Skip(ref rest, BinaryPrimitives.ReadUInt32LittleEndian(rest))))
        {
            return false;
        }

        var width = (flags & 0x80) != 0 ? 2 : 1;
        for (uint flag = 4; flag <= 0x40; flag <<= 1) // StringData
        {
            if ((flags & flag) != 0
                && (rest.Length < 2 || !Skip(ref rest, 2L + (BinaryPrimitives.ReadUInt16LittleEndian(rest) * width))))
            {
                return false;
            }
        }

        string? found = null;
        while (rest.Length >= 4)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            if (size < 4)
            {
                id = found; // the terminal block
                return true;
            }

            if (size < 8 || size > rest.Length)
            {
                return false;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]) == PropertyStoreBlock && !ReadStore(rest[8..(int)size], ref found))
            {
                return false;
            }

            rest = rest[(int)size..];
        }

        return found is null; // no terminal block: an ID read so far is not trusted
    }

    private static bool Skip(ref ReadOnlySpan<byte> rest, long count)
    {
        if (count < 0 || count > rest.Length)
        {
            return false;
        }

        rest = rest[(int)count..];
        return true;
    }

    private static bool ReadStore(ReadOnlySpan<byte> store, ref string? found)
    {
        while (store.Length >= 4)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(store);
            if (size == 0)
            {
                return true;
            }

            if (size < 24 || size > store.Length || BinaryPrimitives.ReadUInt32LittleEndian(store[4..]) != PropertyStorageVersion)
            {
                return false;
            }

            if (new Guid(store.Slice(8, 16)) == AppUserModelFormat && !ReadValues(store[24..(int)size], ref found))
            {
                return false;
            }

            store = store[(int)size..];
        }

        return false;
    }

    private static bool ReadValues(ReadOnlySpan<byte> values, ref string? found)
    {
        while (values.Length >= 4)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(values);
            if (size == 0)
            {
                return true;
            }

            if (size < 9 || size > values.Length)
            {
                return false;
            }

            var value = values[..(int)size];
            if (BinaryPrimitives.ReadUInt32LittleEndian(value[4..]) == AppUserModelIdProperty)
            {
                // size, id, reserved byte, type, padding, length with the terminator (characters; bytes for BSTR), UTF-16.
                if (size < 17)
                {
                    return false;
                }

                var type = BinaryPrimitives.ReadUInt16LittleEndian(value[9..]);
                long length = BinaryPrimitives.ReadUInt32LittleEndian(value[13..]);
                if (type == UnicodeString)
                {
                    length *= 2;
                }
                else if (type != BinaryString)
                {
                    return false;
                }

                if (length < 4 || length % 2 != 0 || length > size - 17
                    || BinaryPrimitives.ReadUInt16LittleEndian(value[(int)(15 + length)..]) != 0)
                {
                    return false;
                }

                var text = Encoding.Unicode.GetString(value.Slice(17, (int)length - 2));
                if (text.Contains('\0', StringComparison.Ordinal) || (found is not null && found != text))
                {
                    return false;
                }

                found = text;
            }

            values = values[(int)size..];
        }

        return false;
    }

    public static string? ReadTarget(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != HeaderSize || !bytes.Slice(4, 16).SequenceEqual(Clsid))
        {
            return null;
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        if ((flags & HasLinkInfo) == 0 || (flags & (ForceNoLinkInfo | HasDarwinId)) != 0)
        {
            return null;
        }

        var offset = HeaderSize;
        if ((flags & HasLinkTargetIdList) != 0)
        {
            if (bytes.Length < offset + 2)
            {
                return null;
            }

            offset += 2 + BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
        }

        if (bytes.Length < offset + 28)
        {
            return null;
        }

        var info = bytes[offset..];
        var size = BinaryPrimitives.ReadUInt32LittleEndian(info);
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
        if (size > info.Length || size < 28 || headerSize < 28 || headerSize > size
            || (BinaryPrimitives.ReadUInt32LittleEndian(info[8..]) & VolumeIdAndLocalBasePath) == 0)
        {
            return null;
        }

        info = info[..(int)size];
        var unicode = headerSize >= 0x24;
        var basePath = Text(info, BinaryPrimitives.ReadUInt32LittleEndian(info[16..]), BinaryPrimitives.ReadUInt32LittleEndian(info[24..]), false);
        if (unicode)
        {
            var baseOffset = BinaryPrimitives.ReadUInt32LittleEndian(info[28..]);
            var suffixOffset = BinaryPrimitives.ReadUInt32LittleEndian(info[32..]);
            if (baseOffset != 0)
            {
                basePath = Text(info, baseOffset, suffixOffset, true);
            }
        }

        return basePath;
    }

    /// <summary>Base path + common suffix (both zero-terminated at their offsets), or null.</summary>
    private static string? Text(ReadOnlySpan<byte> info, uint baseOffset, uint suffixOffset, bool unicode)
    {
        if (ReadZ(info, baseOffset, unicode) is not { Length: > 0 } basePath || ReadZ(info, suffixOffset, unicode) is not { } suffix)
        {
            return null;
        }

        return suffix.Length == 0 ? basePath : basePath.TrimEnd('\\') + @"\" + suffix;
    }

    private static string? ReadZ(ReadOnlySpan<byte> info, uint offset, bool unicode)
    {
        if (offset < 0x1C || offset >= info.Length)
        {
            return null;
        }

        var rest = info[(int)offset..];
        if (unicode)
        {
            for (var i = 0; i + 1 < rest.Length; i += 2)
            {
                if (rest[i] == 0 && rest[i + 1] == 0)
                {
                    return Encoding.Unicode.GetString(rest[..i]);
                }
            }

            return null;
        }

        var end = rest.IndexOf((byte)0);
        if (end < 0)
        {
            return null;
        }

        var text = rest[..end];
        return text.IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0 ? null : Encoding.ASCII.GetString(text);
    }
}

/// <summary>F-035 FR-4: the one place of the binding rule, shared by the search and the re-check (they cannot diverge). Foreign owners are
/// NOT excluded here: S-06 / F-082 decide (a conflict is shown as skipped).</summary>
internal static class ShortcutBinding
{
    /// <summary>The target's own exe, or a file STRICTLY inside a fully trusted root of the target (folder boundary respected).</summary>
    public static bool Binds(ForeignInstallIndex index, RemovalTarget target, NormalizedPath path) =>
        index.GetTargetExecutables(target).Contains(path)
        || index.GetTargetRoots(target).Any(r => r.Trust == RootTrust.Full && path.IsDescendantOf(r.Root.Path));
}
