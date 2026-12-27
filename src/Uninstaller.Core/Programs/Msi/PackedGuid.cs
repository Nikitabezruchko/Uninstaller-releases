namespace Uninstaller.Core.Programs.Msi;

/// <summary>Windows Installer "packed" GUIDs (32 hex digits, groups reversed): UpgradeCodes (F-027) and component clients (S-09).</summary>
internal static class PackedGuid
{
    public static bool IsPacked(string text) => text.Length == 32 && text.All(char.IsAsciiHexDigit);

    /// <summary>Packed (32 hex digits) → "{GUID}" upper case; null if not a packed GUID.</summary>
    public static string? Unpack(string packed)
    {
        if (!IsPacked(packed))
        {
            return null;
        }

        var chars = new char[32];
        Reverse(packed, 0, 8, chars, 0);
        Reverse(packed, 8, 4, chars, 8);
        Reverse(packed, 12, 4, chars, 12);
        for (var i = 16; i < 32; i += 2)
        {
            chars[i] = packed[i + 1];
            chars[i + 1] = packed[i];
        }

        var hex = new string(chars).ToUpperInvariant();
        return $"{{{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}}}";
    }

    private static void Reverse(string source, int start, int length, char[] target, int at)
    {
        for (var i = 0; i < length; i++)
        {
            target[at + i] = source[start + length - 1 - i];
        }
    }
}
