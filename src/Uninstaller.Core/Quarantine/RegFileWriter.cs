using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-039 FR-6 (design §3.3, ADR-004 p.6): a snapshot as a REGEDIT5 .reg — BOM FF FE, UTF-16 LE, CRLF. Pure, no system API
/// (NFR-3). Characters are written as UTF-16 code units as is (no Encoding: nothing is replaced). Data that a text form cannot
/// carry exactly is written as hex(N) with the original bytes, so <see cref="RegFileReader"/> gives back every byte.
/// </summary>
public static class RegFileWriter
{
    public const string Header = "Windows Registry Editor Version 5.00";

    /// <summary>regedit wraps hex lines at this width with ",\" + CRLF + two spaces.</summary>
    internal const int LineWidth = 80;

    internal const string Continuation = "  ";

    public static byte[] Write(RegistrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var text = new StringBuilder();
        Line(text, Header);
        Line(text, string.Empty);
        var hive = RegFileReader.HiveName(snapshot.Hive);
        foreach (var key in snapshot.Keys)
        {
            Line(text, "[" + hive + "\\" + snapshot.SubKeyOf(key) + "]");
            foreach (var value in key.Values)
            {
                WriteValue(text, value);
            }

            Line(text, string.Empty);
        }

        var bytes = new byte[2 + (text.Length * 2)];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        var offset = 2;
        foreach (var chunk in text.GetChunks())
        {
            foreach (var codeUnit in chunk.Span)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), codeUnit);
                offset += 2;
            }
        }

        return bytes;
    }

    private static void WriteValue(StringBuilder text, RegistrySnapshotValue value)
    {
        var line = new StringBuilder(value.Name.Length == 0 ? "@" : Quote(value.Name)).Append('=');
        var data = value.Value.Data.AsSpan();
        var type = value.Value.TypeCode;
        if (type == (uint)RegistryValueType.String && TryText(data) is { } s)
        {
            Line(text, line.Append(Quote(s)).ToString());
            return;
        }

        if (type == (uint)RegistryValueType.DWord && data.Length == 4)
        {
            Line(text, line.Append("dword:").Append(BinaryPrimitives.ReadUInt32LittleEndian(data).ToString("x8", CultureInfo.InvariantCulture)).ToString());
            return;
        }

        line.Append(type == (uint)RegistryValueType.Binary ? "hex:" : "hex(" + type.ToString("x", CultureInfo.InvariantCulture) + "):");
        for (var i = 0; i < data.Length; i++)
        {
            line.Append(data[i].ToString("x2", CultureInfo.InvariantCulture));
            if (i == data.Length - 1)
            {
                break;
            }

            line.Append(',');
            if (line.Length > LineWidth - 4)
            {
                // "xx," never takes the line over the width with the "\" that follows.
                Line(text, line.Append('\\').ToString());
                line.Clear().Append(Continuation);
            }
        }

        Line(text, line.ToString());
    }

    /// <summary>REG_SZ as "…" only when the text form gives back the same bytes: even length, exactly one terminating NUL, no
    /// inner NUL, no control character, no unpaired surrogate (AC-2, AC-3).</summary>
    private static string? TryText(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data.Length % 2 != 0 || data[^1] != 0 || data[^2] != 0)
        {
            return null;
        }

        var chars = new char[(data.Length / 2) - 1];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(data[(i * 2)..]);
        }

        var s = new string(chars);
        return RegistrySnapshotReader.IsRepresentable(s) ? s : null;
    }

    /// <summary>"…" with only \ and " escaped.</summary>
    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static void Line(StringBuilder text, string line) => text.Append(line).Append("\r\n");
}
