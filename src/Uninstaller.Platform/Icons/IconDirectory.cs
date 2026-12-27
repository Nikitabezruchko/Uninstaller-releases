namespace Uninstaller.Platform.Icons;

/// <summary>One image of an icon group: its size, depth and where its data is (a resource id or a file offset).</summary>
internal readonly record struct IconEntry(int Width, int Height, int BitCount, int Bytes, int IdOrOffset);

/// <summary>Reads the directory of an icon group (RT_GROUP_ICON resource: 14-byte entries) or of an .ico file (16-byte entries). Pure parsing, never throws on bad data.</summary>
internal static class IconDirectory
{
    public static List<IconEntry> ParseGroupResource(ReadOnlySpan<byte> data) => Parse(data, entrySize: 14, idOrOffsetAt: 12, idOrOffsetSize: 2);

    public static List<IconEntry> ParseIcoFile(ReadOnlySpan<byte> data) => Parse(data, entrySize: 16, idOrOffsetAt: 12, idOrOffsetSize: 4);

    /// <summary>The nearest variant that is not smaller than <paramref name="pixelSize"/> (more colors first); none is big enough — the biggest (F-021 FR-6).</summary>
    public static IconEntry? Choose(IReadOnlyList<IconEntry> entries, int pixelSize)
    {
        IconEntry? best = null;
        foreach (var entry in entries)
        {
            if (best is not { } current)
            {
                best = entry;
                continue;
            }

            var entryFits = entry.Width >= pixelSize;
            var currentFits = current.Width >= pixelSize;
            var better = entryFits != currentFits
                ? entryFits
                : entryFits
                    ? entry.Width < current.Width || (entry.Width == current.Width && entry.BitCount > current.BitCount)
                    : entry.Width > current.Width || (entry.Width == current.Width && entry.BitCount > current.BitCount);
            if (better)
            {
                best = entry;
            }
        }

        return best;
    }

    private static List<IconEntry> Parse(ReadOnlySpan<byte> data, int entrySize, int idOrOffsetAt, int idOrOffsetSize)
    {
        var result = new List<IconEntry>();
        if (data.Length < 6 || BitConverter.ToUInt16(data[2..]) != 1)
        {
            return result; // not an icon directory (type 1)
        }

        int count = BitConverter.ToUInt16(data[4..]);
        for (var i = 0; i < count; i++)
        {
            var at = 6 + (i * entrySize);
            if (at + entrySize > data.Length)
            {
                break;
            }

            var entry = data.Slice(at, entrySize);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            var idOrOffset = idOrOffsetSize == 2 ? BitConverter.ToUInt16(entry[idOrOffsetAt..]) : BitConverter.ToInt32(entry[idOrOffsetAt..]);
            result.Add(new IconEntry(width, height, BitConverter.ToUInt16(entry[6..]), BitConverter.ToInt32(entry[8..]), idOrOffset));
        }

        return result;
    }
}
