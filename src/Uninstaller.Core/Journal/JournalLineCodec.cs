using System.Globalization;
using System.Text.Json;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Journal;

/// <summary>
/// One journal record = one JSON line (ADR-005 p.2): v, ts, op, kind, program{name,version,publisher},
/// target{type,path,name,view}, result, data. Absent values are not written. Codes are enum member names.
/// </summary>
public static class JournalLineCodec
{
    public const int FormatVersion = 1;

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static readonly Dictionary<string, JournalActionKind> Kinds = Names<JournalActionKind>();
    private static readonly Dictionary<string, JournalTargetType> TargetTypes = Names<JournalTargetType>();
    private static readonly Dictionary<string, JournalResult> Results = Names<JournalResult>();
    private static readonly Dictionary<string, RegistryView> Views = Names<RegistryView>();

    /// <summary>The line without the terminating "\n"; never contains '\r' or '\n'.</summary>
    public static string Encode(DateTimeOffset timestampUtc, JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return JsonLines.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", FormatVersion);
            writer.WriteString("ts", timestampUtc.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));
            if (entry.OperationId is { } operation)
            {
                writer.WriteString("op", operation.ToString("D"));
            }

            writer.WriteString("kind", entry.Kind.ToString());
            if (entry.Program is { } program)
            {
                writer.WriteStartObject("program");
                writer.WriteString("name", Clean(program.Name));
                WriteOptional(writer, "version", program.Version);
                WriteOptional(writer, "publisher", program.Publisher);
                writer.WriteEndObject();
            }

            if (entry.Target is { } target)
            {
                writer.WriteStartObject("target");
                writer.WriteString("type", target.Type.ToString());
                writer.WriteString("path", Clean(target.Path));
                WriteOptional(writer, "name", target.ValueName);
                if (target.View is { } view)
                {
                    writer.WriteString("view", view.ToString());
                }

                writer.WriteEndObject();
            }

            writer.WriteString("result", entry.Result.ToString());
            if (entry.Data.Count > 0)
            {
                writer.WriteStartObject("data");
                foreach (var (key, value) in entry.Data)
                {
                    writer.WriteString(Clean(key), Clean(value));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        });
    }

    /// <summary>The record, or null if the line is not a readable record of a supported version (FR-11).</summary>
    public static JournalRecord? TryDecode(ReadOnlySpan<byte> line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var v) || v is < 1 or > FormatVersion
                || !TryString(root, "ts", out var ts)
                || !DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
                || !TryString(root, "kind", out var kindCode))
            {
                return null;
            }

            var entry = new JournalEntry(Kinds.GetValueOrDefault(kindCode), ReadEnum(root, "result", Results))
            {
                OperationId = TryString(root, "op", out var op) && Guid.TryParse(op, out var operation) ? operation : null,
                Program = ReadProgram(root),
                Target = ReadTarget(root),
                Data = ReadData(root),
            };
            return new JournalRecord(timestamp, kindCode, entry);
        }
    }

    private static JournalProgram? ReadProgram(JsonElement root)
    {
        if (!root.TryGetProperty("program", out var program) || program.ValueKind != JsonValueKind.Object || !TryString(program, "name", out var name))
        {
            return null;
        }

        return new JournalProgram(
            name,
            TryString(program, "version", out var version) ? version : null,
            TryString(program, "publisher", out var publisher) ? publisher : null);
    }

    private static JournalTarget? ReadTarget(JsonElement root)
    {
        if (!root.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object || !TryString(target, "path", out var path))
        {
            return null;
        }

        RegistryView? view = TryString(target, "view", out var viewCode) && Views.TryGetValue(viewCode, out var known) ? known : null;
        return new JournalTarget(ReadEnum(target, "type", TargetTypes), path, TryString(target, "name", out var name) ? name : null, view);
    }

    private static IReadOnlyDictionary<string, string> ReadData(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, string>();
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                result[property.Name] = property.Value.GetString()!;
            }
        }

        return result;
    }

    private static T ReadEnum<T>(JsonElement element, string name, Dictionary<string, T> names)
        where T : struct, Enum =>
        TryString(element, name, out var code) ? names.GetValueOrDefault(code) : default;

    private static bool TryString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, Clean(value));
        }
    }

    /// <summary>Unpaired surrogates become U+FFFD: the writer would reject them, and the record must still be written.</summary>
    private static string Clean(string value) => JsonLines.Clean(value);

    private static Dictionary<string, T> Names<T>()
        where T : struct, Enum =>
        Enum.GetValues<T>().ToDictionary(v => v.ToString(), v => v, StringComparer.Ordinal);
}
