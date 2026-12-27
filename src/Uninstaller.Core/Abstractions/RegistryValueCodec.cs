using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Uninstaller.Core.Abstractions;

/// <summary>Registry bytes ↔ <see cref="RegistryValue"/> (FR-1). Pure. REG_EXPAND_SZ is never expanded.</summary>
public static class RegistryValueCodec
{
    /// <exception cref="SystemIoException">Other: typed data of a wrong size (odd UTF-16 length, DWORD not 4 bytes, QWORD not 8).</exception>
    public static RegistryValue Decode(uint type, ReadOnlySpan<byte> data, string target = "")
    {
        switch (type)
        {
            case (uint)RegistryValueType.String:
                return RegistryValue.String(DecodeString(data, target));
            case (uint)RegistryValueType.ExpandString:
                return RegistryValue.ExpandString(DecodeString(data, target));
            case (uint)RegistryValueType.MultiString:
                return RegistryValue.MultiString(DecodeMultiString(data, target));
            case (uint)RegistryValueType.DWord:
                return data.Length == 4
                    ? RegistryValue.DWord(BinaryPrimitives.ReadUInt32LittleEndian(data))
                    : throw Malformed(target, "REG_DWORD must be 4 bytes.");
            case (uint)RegistryValueType.QWord:
                return data.Length == 8
                    ? RegistryValue.QWord(BinaryPrimitives.ReadUInt64LittleEndian(data))
                    : throw Malformed(target, "REG_QWORD must be 8 bytes.");
            case (uint)RegistryValueType.Binary:
                return RegistryValue.Binary(data);
            case (uint)RegistryValueType.None:
                return RegistryValue.None(data);
            default:
                return RegistryValue.Raw(type, data);
        }
    }

    public static (uint Type, byte[] Data) Encode(RegistryValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value switch
        {
            RegistryStringValue s => ((uint)RegistryValueType.String, Utf16(s.Value + "\0")),
            RegistryExpandStringValue s => ((uint)RegistryValueType.ExpandString, Utf16(s.Value + "\0")),
            RegistryMultiStringValue m => ((uint)RegistryValueType.MultiString, Utf16(string.Concat(m.Values.Select(v => v + "\0")) + "\0")),
            RegistryDWordValue d => ((uint)RegistryValueType.DWord, LittleEndian32(d.Value)),
            RegistryQWordValue q => ((uint)RegistryValueType.QWord, LittleEndian64(q.Value)),
            RegistryBinaryValue b => ((uint)RegistryValueType.Binary, b.Data.ToArray()),
            RegistryNoneValue n => ((uint)RegistryValueType.None, n.Data.ToArray()),
            RegistryRawValue r => ((uint)r.Type, r.Data.ToArray()),
            _ => throw new ArgumentException($"Unknown registry value type {value.GetType()}.", nameof(value)),
        };
    }

    /// <summary>UTF-16; exactly one trailing NUL is removed (inner NULs kept; no terminator — read as is).</summary>
    private static string DecodeString(ReadOnlySpan<byte> data, string target)
    {
        var text = Chars(data, target);
        return text.EndsWith('\0') ? text[..^1] : text;
    }

    /// <summary>Each string + NUL, then NUL. Tolerant: a missing final terminator is accepted.</summary>
    private static List<string> DecodeMultiString(ReadOnlySpan<byte> data, string target)
    {
        var text = Chars(data, target);
        if (text.EndsWith('\0'))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            return [];
        }

        var items = text.Split('\0').ToList();
        if (text.EndsWith('\0'))
        {
            items.RemoveAt(items.Count - 1);
        }

        return items;
    }

    private static string Chars(ReadOnlySpan<byte> data, string target)
    {
        if (data.Length % 2 != 0)
        {
            throw Malformed(target, "UTF-16 data has an odd length.");
        }

        var chars = new char[data.Length / 2];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(data[(i * 2)..]);
        }

        return new string(chars);
    }

    private static byte[] Utf16(string text) => MemoryMarshal.AsBytes(text.AsSpan()).ToArray();

    private static byte[] LittleEndian32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] LittleEndian64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return bytes;
    }

    private static SystemIoException Malformed(string target, string message) => new(IoErrorKind.Other, target, message);
}
