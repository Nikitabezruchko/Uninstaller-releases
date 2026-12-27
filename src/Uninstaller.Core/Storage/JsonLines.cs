using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Storage;

/// <summary>
/// The JSONL reader/writer shared by the journal (F-005) and the quarantine manifest (F-038 NFR-5, ADR-005): one JSON object
/// per line, UTF-8 without BOM, lines split by the byte '\n', a file left with a cut last line is terminated before the next
/// record (FR-12 of both features).
/// </summary>
public static class JsonLines
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Cyrillic and other text stays readable; control characters, '"' and '\' are still escaped, so no raw line break.</summary>
    public static JsonWriterOptions WriterOptions { get; } = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>One line (without "\n") written by <paramref name="write"/>; never contains '\r' or '\n'.</summary>
    public static string Write(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Lines of <paramref name="content"/> split by the byte '\n', numbered from 1 (blank lines count but are not returned).
    /// <see cref="Line.IsTerminated"/> is false only for a last line without '\n'. A '\r' before '\n' is not part of the line.
    /// </summary>
    public static IReadOnlyList<Line> Split(ReadOnlyMemory<byte> content)
    {
        var lines = new List<Line>();
        var number = 0;
        var offset = 0;
        var span = content.Span;
        while (offset < span.Length)
        {
            number++;
            var end = span[offset..].IndexOf((byte)'\n');
            var terminated = end >= 0;
            var length = terminated ? end : span.Length - offset;
            var line = content.Slice(offset, length);
            offset += terminated ? length + 1 : length;
            if (!line.Span.Trim((ReadOnlySpan<byte>)[(byte)' ', (byte)'\t', (byte)'\r']).IsEmpty)
            {
                lines.Add(new Line(number, line, terminated));
            }
        }

        return lines;
    }

    /// <summary>True if the bytes are valid UTF-8 (a line with bad bytes is unreadable as a whole, not "repaired").</summary>
    public static bool IsValidUtf8(ReadOnlySpan<byte> line)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(line);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// True if the line is the beginning of a JSON value cut short (a record whose write was interrupted, then terminated by
    /// <see cref="TerminateLastLine"/>): every byte read so far is valid JSON, but the value is not complete.
    /// </summary>
    public static bool IsCutShort(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
        var started = false;
        var completed = false;
        try
        {
            while (reader.Read())
            {
                if (reader.CurrentDepth == 0)
                {
                    started |= reader.TokenType == JsonTokenType.StartObject;
                    completed |= reader.TokenType == JsonTokenType.EndObject;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        // Only a record object that was begun and never closed: garbage, zeros or a complete value are not "cut short".
        return started && !completed;
    }

    /// <summary>
    /// FR-12: a file whose last line was cut (no final "\n") gets "\n" first, so the next record starts on its own line.
    /// A missing file is left missing. Errors are those of <see cref="IFileSystem.ReadAllBytes"/>/<see cref="IFileSystem.AppendLine"/>.
    /// </summary>
    public static void TerminateLastLine(IFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        byte[] content;
        try
        {
            content = files.ReadAllBytes(path);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return;
        }

        if (content.Length > 0 && content[^1] != (byte)'\n')
        {
            files.AppendLine(path, string.Empty);
        }
    }

    /// <summary>Unpaired surrogates become U+FFFD: the writer would reject them, and a display text must still be written.</summary>
    public static string Clean(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder? builder = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!IsPaired(value, i))
            {
                builder ??= new StringBuilder(value, 0, i, value.Length);
                builder.Append('�');
                continue;
            }

            builder?.Append(c);
        }

        return builder?.ToString() ?? value;
    }

    /// <summary>True if the text has an unpaired surrogate (such a path cannot be stored losslessly in JSON).</summary>
    public static bool HasUnpairedSurrogate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        for (var i = 0; i < value.Length; i++)
        {
            if (!IsPaired(value, i))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPaired(string value, int i)
    {
        var c = value[i];
        return char.IsHighSurrogate(c)
            ? i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])
            : !char.IsLowSurrogate(c) || (i > 0 && char.IsHighSurrogate(value[i - 1]));
    }

    /// <summary>One non-blank line: its number in the file (from 1), its bytes, whether it ends with '\n'.</summary>
    public readonly record struct Line(int Number, ReadOnlyMemory<byte> Bytes, bool IsTerminated);
}
