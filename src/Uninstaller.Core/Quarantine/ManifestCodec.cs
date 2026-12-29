using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Quarantine;

/// <summary>A decoded manifest line (design §4.1).</summary>
internal abstract record ManifestLine;

internal sealed record HeaderLine(QuarantineHeader Header) : ManifestLine;

/// <summary>A header of a schema newer than supported whose fields could not be read.</summary>
internal sealed record IncompatibleHeaderLine(int SchemaVersion) : ManifestLine;

internal sealed record PlannedLine(
    int Item,
    QuarantineItemKind Kind,
    string KindCode,
    string Source,
    string? ValueName,
    string? VolumeId,
    FileAttributes Attributes,
    long SizeBytes,
    string? Slot,
    IReadOnlyDictionary<string, string> Data) : ManifestLine;

internal sealed record OutcomeLine(int Item, QuarantineOutcome Outcome, string? Reason, string? ActualPath = null) : ManifestLine
{
    public string? Proof { get; init; }
}

internal sealed record UntrustedLine(string Root) : ManifestLine;

/// <summary>A readable line of a kind this version does not know: skipped (ADR-004 p.3, ред. 3).</summary>
internal sealed record UnknownLine(string Type) : ManifestLine;

/// <summary>
/// One manifest line = one JSON object (schema 1, ADR-004 p.3, design §4.1). Absent values are not written; unknown fields are
/// ignored. Writer options are those of the journal (<see cref="JsonLines"/>). Source paths, value names and data are stored
/// losslessly: text with an unpaired surrogate is refused (ArgumentException) rather than altered.
/// </summary>
internal static class ManifestCodec
{
    public const int SchemaVersion = 1;

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static readonly Dictionary<string, QuarantineItemKind> Kinds = Names<QuarantineItemKind>();
    private static readonly Dictionary<string, QuarantineOutcome> Outcomes = Names<QuarantineOutcome>();
    private static readonly Dictionary<string, QuarantineMode> Modes = Names<QuarantineMode>();

    public static string EncodeHeader(QuarantineHeader header) => JsonLines.Write(writer =>
    {
        var program = header.Info.Program;
        writer.WriteStartObject();
        writer.WriteString("t", "Header");
        writer.WriteNumber("v", header.SchemaVersion);
        writer.WriteString("op", header.OperationId.ToString("D"));
        WriteTime(writer, header.StartedUtc);
        writer.WriteStartObject("program");
        writer.WriteString("name", JsonLines.Clean(program.Name));
        WriteOptional(writer, "version", program.Version is null ? null : JsonLines.Clean(program.Version));
        WriteOptional(writer, "publisher", program.Publisher is null ? null : JsonLines.Clean(program.Publisher));
        writer.WriteString("id", JsonLines.Clean(program.ProgramId));
        writer.WriteEndObject();
        writer.WriteBoolean("additional", header.Info.IsAdditionalTarget);
        writer.WriteString("mode", header.Info.Mode.ToString());
        writer.WriteEndObject();
    });

    /// <exception cref="ArgumentException">Text with an unpaired surrogate (cannot be stored losslessly).</exception>
    public static string EncodePlanned(DateTimeOffset timestampUtc, int item, QuarantinePlanRequest request, string volumeId, string? slot)
    {
        RequireLossless(request.Source, nameof(request.Source));
        if (request.ValueName is not null)
        {
            RequireLossless(request.ValueName, nameof(request.ValueName));
        }

        foreach (var (key, value) in request.Data)
        {
            RequireLossless(key, nameof(request.Data));
            RequireLossless(value, nameof(request.Data));
        }

        return JsonLines.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("t", "Planned");
            WriteTime(writer, timestampUtc);
            writer.WriteNumber("i", item);
            writer.WriteString("kind", request.Kind.ToString());
            writer.WriteString("source", request.Source);
            WriteOptional(writer, "value", request.ValueName);
            writer.WriteString("volume", volumeId);
            writer.WriteNumber("attr", (int)request.Attributes);
            writer.WriteNumber("size", request.SizeBytes);
            WriteOptional(writer, "slot", slot);
            if (request.Data.Count > 0)
            {
                writer.WriteStartObject("data");
                foreach (var (key, value) in request.Data)
                {
                    writer.WriteString(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        });
    }

    /// <summary>Maximum number of remaining keys written into a PartiallyDeleted line (a line stays bounded, ADR-004 p.3 ред. 4).</summary>
    public const int MaxRemaining = 100;

    /// <param name="remaining">PartiallyDeleted of a registry key: the remaining keys; the first <see cref="MaxRemaining"/> are
    /// written as "remaining", the count as "remainingCount".</param>
    public static string EncodeOutcome(
        DateTimeOffset timestampUtc, int item, QuarantineOutcome outcome, string? reason, IReadOnlyList<string>? remaining = null, string? actualPath = null,
        string? proof = null) => JsonLines.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("t", outcome.ToString());
        WriteTime(writer, timestampUtc);
        writer.WriteNumber("i", item);
        WriteOptional(writer, "reason", reason is null ? null : JsonLines.Clean(reason));
        WriteOptional(writer, "actualPath", actualPath);
        WriteOptional(writer, "proof", proof);
        if (remaining is not null)
        {
            writer.WriteStartArray("remaining");
            foreach (var key in remaining.Take(MaxRemaining))
            {
                writer.WriteStringValue(JsonLines.Clean(key));
            }

            writer.WriteEndArray();
            writer.WriteNumber("remainingCount", remaining.Count);
        }

        writer.WriteEndObject();
    });

    public static string EncodeUntrusted(DateTimeOffset timestampUtc, string root) => JsonLines.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("t", "Untrusted");
        WriteTime(writer, timestampUtc);
        writer.WriteString("root", JsonLines.Clean(root));
        writer.WriteEndObject();
    });

    /// <summary>The decoded line, or null if it is not a readable line (bad UTF-8, not JSON, required fields missing).</summary>
    public static ManifestLine? TryDecode(ReadOnlySpan<byte> line)
    {
        if (!JsonLines.IsValidUtf8(line))
        {
            return null;
        }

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
            if (root.ValueKind != JsonValueKind.Object || !TryString(root, "t", out var type))
            {
                return null;
            }

            return type switch
            {
                "Header" => DecodeHeader(root),
                "Planned" => DecodePlanned(root),
                "Untrusted" => TryString(root, "root", out var path) ? new UntrustedLine(path) : null,
                _ when Outcomes.TryGetValue(type, out var outcome) => TryInt(root, "i", out var item) && item > 0
                    ? new OutcomeLine(item, outcome, TryString(root, "reason", out var reason) ? reason : null,
                        TryString(root, "actualPath", out var actual) ? actual : null)
                    { Proof = TryString(root, "proof", out var proof) ? proof : null }
                    : null,
                _ => new UnknownLine(type),
            };
        }
    }

    private static ManifestLine? DecodeHeader(JsonElement root)
    {
        if (!TryInt(root, "v", out var version) || version < 1)
        {
            return null;
        }

        if (TryString(root, "op", out var op) && Guid.TryParseExact(op, "D", out var operationId)
            && TryTime(root, out var started)
            && root.TryGetProperty("program", out var program) && program.ValueKind == JsonValueKind.Object
            && TryString(program, "name", out var name) && TryString(program, "id", out var id)
            && TryString(root, "mode", out var modeCode) && Modes.TryGetValue(modeCode, out var mode))
        {
            var additional = root.TryGetProperty("additional", out var flag) && flag.ValueKind == JsonValueKind.True;
            var info = new QuarantineSessionInfo(
                new QuarantineProgram(
                    name,
                    TryString(program, "version", out var programVersion) ? programVersion : null,
                    TryString(program, "publisher", out var publisher) ? publisher : null,
                    id),
                additional,
                mode);
            return new HeaderLine(new QuarantineHeader(operationId, info, started, version));
        }

        return version > SchemaVersion ? new IncompatibleHeaderLine(version) : null;
    }

    private static PlannedLine? DecodePlanned(JsonElement root)
    {
        if (!TryInt(root, "i", out var item) || item <= 0 || !TryString(root, "kind", out var kindCode) || !TryString(root, "source", out var source))
        {
            return null;
        }

        var size = root.TryGetProperty("size", out var sizeElement) && sizeElement.ValueKind == JsonValueKind.Number
                   && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
        return new PlannedLine(
            item,
            Kinds.GetValueOrDefault(kindCode),
            kindCode,
            source,
            TryString(root, "value", out var value) ? value : null,
            TryString(root, "volume", out var volume) ? volume : null,
            TryInt(root, "attr", out var attributes) ? (FileAttributes)attributes : 0,
            size,
            TryString(root, "slot", out var slot) ? slot : null,
            ReadData(root));
    }

    private static IReadOnlyDictionary<string, string> ReadData(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return ReadOnlyDictionary<string, string>.Empty;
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

    private static void RequireLossless(string value, string name)
    {
        if (JsonLines.HasUnpairedSurrogate(value))
        {
            throw new ArgumentException("The text has an unpaired surrogate and cannot be stored losslessly.", name);
        }
    }

    private static void WriteTime(Utf8JsonWriter writer, DateTimeOffset utc) =>
        writer.WriteString("ts", utc.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static bool TryTime(JsonElement element, out DateTimeOffset value)
    {
        value = default;
        return TryString(element, "ts", out var text)
               && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    private static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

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

    private static Dictionary<string, T> Names<T>()
        where T : struct, Enum =>
        Enum.GetValues<T>().ToDictionary(v => v.ToString(), v => v, StringComparer.Ordinal);
}
