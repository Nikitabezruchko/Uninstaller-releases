using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-039 FR-7 (design §3.3): reads back exactly what <see cref="RegFileWriter"/> produces — nothing more. Hives HKLM/HKCU; the first
/// key is the root, the others are unique descendants of it; values belong to the current key and are unique in it; continuation
/// lines are joined; numbers are lower-case hex, two digits a byte. Any deviation (a deletion "[-…]" or "=-", a comment, another
/// header, a stray CR/LF) makes the whole file invalid. Pure (NFR-3).
/// </summary>
public static class RegFileReader
{
    private const string LocalMachine = "HKEY_LOCAL_MACHINE";
    private const string CurrentUser = "HKEY_CURRENT_USER";

    /// <returns>The snapshot, or null with the reason in <paramref name="error"/>.</returns>
    public static RegistrySnapshot? TryRead(ReadOnlySpan<byte> file, out string? error)
    {
        try
        {
            error = null;
            return Read(file);
        }
        catch (FormatException e)
        {
            error = e.Message;
            return null;
        }
    }

    internal static string HiveName(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => LocalMachine,
        RegistryHive.CurrentUser => CurrentUser,
        _ => throw new ArgumentOutOfRangeException(nameof(hive), hive, "Undefined registry hive."),
    };

    private static RegistrySnapshot Read(ReadOnlySpan<byte> file)
    {
        var lines = Lines(file);
        if (lines.Count < 2 || lines[0] != RegFileWriter.Header || lines[1].Length != 0)
        {
            throw Bad("no REGEDIT5 header");
        }

        RegistryHive? hive = null;
        string? root = null;
        var keys = new List<RegistrySnapshotKey>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 2;
        while (i < lines.Count)
        {
            var (keyHive, subKey) = KeyLine(lines[i++]);
            string relative;
            if (root is null)
            {
                hive = keyHive;
                root = subKey;
                relative = string.Empty;
            }
            else if (keyHive == hive && subKey.Length > root.Length + 1 && subKey[root.Length] == '\\'
                     && subKey.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                relative = subKey[(root.Length + 1)..];
            }
            else
            {
                throw Bad("a key outside the root");
            }

            var separator = relative.LastIndexOf('\\');
            if (separator >= 0 && !seenKeys.Contains(relative[..separator]))
            {
                throw Bad("a missing parent key");
            }

            if (!seenKeys.Add(relative))
            {
                throw Bad("a repeated key");
            }

            var values = new List<RegistrySnapshotValue>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                if (i >= lines.Count)
                {
                    throw Bad("a key block is not terminated");
                }

                var line = lines[i++];
                if (line.Length == 0)
                {
                    break;
                }

                System.Text.StringBuilder? joined = null;
                while (line.EndsWith(",\\", StringComparison.Ordinal))
                {
                    if (i >= lines.Count || !lines[i].StartsWith(RegFileWriter.Continuation, StringComparison.Ordinal)
                        || lines[i].Length == RegFileWriter.Continuation.Length || lines[i][RegFileWriter.Continuation.Length] == ' ')
                    {
                        throw Bad("a broken continuation line");
                    }

                    (joined ??= new()).Append(line.AsSpan(0, line.Length - 1));
                    line = lines[i++][RegFileWriter.Continuation.Length..];
                }

                var value = ValueLine(joined is null ? line : joined.Append(line).ToString());
                if (!names.Add(value.Name))
                {
                    throw Bad("a repeated value");
                }

                values.Add(value);
            }

            keys.Add(new RegistrySnapshotKey(relative, values));
        }

        return root is null ? throw Bad("no key") : new RegistrySnapshot(hive!.Value, root, keys);
    }

    /// <summary>UTF-16 LE after the BOM, split on CRLF; the file ends with CRLF; no other CR or LF.</summary>
    private static List<string> Lines(ReadOnlySpan<byte> file)
    {
        if (file.Length < 2 || file[0] != 0xFF || file[1] != 0xFE || file.Length % 2 != 0)
        {
            throw Bad("no UTF-16 LE BOM");
        }

        var chars = new char[(file.Length - 2) / 2];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(file[(2 + (i * 2))..]);
        }

        var text = new string(chars);
        if (!text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            throw Bad("the last line is not terminated");
        }

        var lines = text[..^2].Split("\r\n");
        return lines.Any(l => l.Contains('\r', StringComparison.Ordinal) || l.Contains('\n', StringComparison.Ordinal))
            ? throw Bad("a stray line break")
            : [.. lines];
    }

    private static (RegistryHive Hive, string SubKey) KeyLine(string line)
    {
        var open = line.IndexOf('[', StringComparison.Ordinal);
        var close = line.LastIndexOf(']');
        if (open != 0 || close != line.Length - 1)
        {
            throw Bad("a key line expected");
        }

        var name = line[1..^1];
        foreach (var (prefix, hive) in new[] { (LocalMachine, RegistryHive.LocalMachine), (CurrentUser, RegistryHive.CurrentUser) })
        {
            if (name.StartsWith(prefix + "\\", StringComparison.Ordinal))
            {
                var subKey = name[(prefix.Length + 1)..];
                if (!RegistrySnapshotReader.IsRepresentable(subKey) || subKey.Split('\\').Any(s => s is "" or "." or ".."))
                {
                    throw Bad("an invalid key segment");
                }

                return (hive, subKey);
            }
        }

        throw Bad("an unsupported hive or a deletion");
    }

    private static RegistrySnapshotValue ValueLine(string line)
    {
        string name;
        int position;
        if (line.StartsWith("@=", StringComparison.Ordinal))
        {
            name = string.Empty;
            position = 2;
        }
        else if (line.StartsWith('"'))
        {
            position = 0;
            name = Quoted(line, ref position);
            if (name.Length == 0 || !RegistrySnapshotReader.IsRepresentable(name) || position >= line.Length || line[position] != '=')
            {
                throw Bad("'=' expected");
            }

            position++;
        }
        else
        {
            throw Bad("a value line expected");
        }

        var data = line[position..];
        if (data.StartsWith('"'))
        {
            var end = 0;
            var text = Quoted(data, ref end);
            if (end != data.Length || !RegistrySnapshotReader.IsRepresentable(text))
            {
                throw Bad("text after a string");
            }

            var bytes = new byte[(text.Length + 1) * 2];
            for (var i = 0; i < text.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), text[i]);
            }

            return new RegistrySnapshotValue(name, new RegistryValueBytes((uint)RegistryValueType.String, [.. bytes]));
        }

        if (data.StartsWith("dword:", StringComparison.Ordinal))
        {
            var digits = data["dword:".Length..];
            if (digits.Length != 8 || !IsLowerHex(digits))
            {
                throw Bad("a malformed dword");
            }

            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, uint.Parse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
            return new RegistrySnapshotValue(name, new RegistryValueBytes((uint)RegistryValueType.DWord, [.. bytes]));
        }

        uint type;
        string hex;
        if (data.StartsWith("hex:", StringComparison.Ordinal))
        {
            type = (uint)RegistryValueType.Binary;
            hex = data["hex:".Length..];
        }
        else if (data.StartsWith("hex(", StringComparison.Ordinal) && data.IndexOf("):", StringComparison.Ordinal) is var close and > 4)
        {
            var code = data[4..close];
            if (code.Length > 8 || !IsLowerHex(code) || (code.Length > 1 && code[0] == '0'))
            {
                throw Bad("a malformed type");
            }

            type = uint.Parse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            hex = data[(close + 2)..];
        }
        else
        {
            throw Bad("unsupported data");
        }

        return new RegistrySnapshotValue(name, new RegistryValueBytes(type, HexBytes(hex)));
    }

    /// <summary>"…" from <paramref name="position"/> (at the opening quote); only \\ and \" escapes. Position ends after the closing quote.</summary>
    private static string Quoted(string line, ref int position)
    {
        var result = new System.Text.StringBuilder();
        position++;
        while (position < line.Length)
        {
            var c = line[position++];
            if (c == '"')
            {
                return result.ToString();
            }

            if (c == '\\')
            {
                if (position >= line.Length || line[position] is not ('\\' or '"'))
                {
                    throw Bad("an unsupported escape");
                }

                c = line[position++];
            }

            result.Append(c);
        }

        throw Bad("an unterminated string");
    }

    private static ImmutableArray<byte> HexBytes(string hex)
    {
        if (hex.Length == 0)
        {
            return [];
        }

        if (hex.Length % 3 != 2)
        {
            throw Bad("a malformed byte list");
        }

        var bytes = ImmutableArray.CreateBuilder<byte>((hex.Length / 3) + 1);
        for (var i = 0; i < hex.Length; i += 3)
        {
            if ((i > 0 && hex[i - 1] != ',') || !IsDigit(hex[i]) || !IsDigit(hex[i + 1]))
            {
                throw Bad("a malformed byte");
            }

            bytes.Add(byte.Parse(hex.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
        }

        return bytes.MoveToImmutable();
    }

    private static bool IsDigit(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');

    private static bool IsLowerHex(string s) => s.Length > 0 && s.All(IsDigit);

    private static FormatException Bad(string what) => new("Not a .reg written by this application: " + what + ".");
}
