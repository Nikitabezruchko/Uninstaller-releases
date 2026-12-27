using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Uninstaller.Core.Settings;

/// <summary>
/// settings.json (F-004 FR-4, ADR-005 p.3): field-by-field reading — an invalid field falls back to its own default with a
/// warning, the others keep their values. Strict UTF-8, an optional BOM is skipped.
/// </summary>
public static class SettingsSerializer
{
    public const int SchemaVersion = 1;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Dictionary<string, AppTheme> Themes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dark"] = AppTheme.Dark,
        ["Light"] = AppTheme.Light,
        ["System"] = AppTheme.System,
    };

    private static readonly Dictionary<string, AppLanguage> Languages =
        Enum.GetValues<AppLanguage>().ToDictionary(AppLanguages.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the file content over <paramref name="defaults"/>. Null — unreadable as a whole (not UTF-8, not JSON, the root is
    /// not an object): the caller renames the file (FR-5). Each invalid field is a warning in <paramref name="logger"/>.
    /// </summary>
    /// <param name="systemDriveRoot">"C:\" — the volume the current quarantine folder must be on (FR-9).</param>
    public static AppSettings? Read(ReadOnlySpan<byte> content, AppSettings defaults, string systemDriveRoot, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(logger);
        if (content.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            content = content[3..];
        }

        JsonDocument document;
        try
        {
            _ = StrictUtf8.GetCharCount(content);
            document = JsonDocument.Parse(content.ToArray());
        }
        catch (Exception e) when (e is DecoderFallbackException or JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object ? ReadObject(root, defaults, systemDriveRoot, logger) : null;
        }
    }

    /// <summary>UTF-8 JSON without BOM, every field written (including the schema version).</summary>
    public static byte[] Write(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("theme", settings.Theme.ToString());
            writer.WriteString("language", AppLanguages.Code(settings.Language));
            writer.WriteBoolean("autoRefresh", settings.AutoRefresh);
            writer.WriteBoolean("showSystemComponents", settings.ShowSystemComponents);
            writer.WriteBoolean("silentUninstall", settings.SilentUninstall);
            writer.WriteBoolean("closeProcesses", settings.CloseProcesses);
            writer.WriteBoolean("showLowConfidence", settings.ShowLowConfidence);
            writer.WriteBoolean("showOtherPrograms", settings.ShowOtherPrograms);
            writer.WriteBoolean("explorerMenuEnabled", settings.ExplorerMenuEnabled);
            writer.WriteBoolean("checkUpdatesAutomatically", settings.CheckUpdatesAutomatically);
            if (settings.LastUpdateCheckUtc is { } lastCheck)
            {
                writer.WriteString("lastUpdateCheckUtc", lastCheck.ToUniversalTime());
            }

            if (settings.SkippedUpdateVersion is { } skipped)
            {
                writer.WriteString("skippedUpdateVersion", skipped);
            }

            writer.WriteNumber("quarantineRetentionDays", settings.QuarantineRetentionDays);
            writer.WriteBoolean("useFileQuarantine", settings.UseFileQuarantine);
            writer.WriteNumber("permanentDeleteThresholdBytes", settings.PermanentDeleteThresholdBytes);
            writer.WriteNumber("quarantineLimitBytes", settings.QuarantineLimitBytes);
            writer.WriteString("quarantineFolder", settings.QuarantineFolder);
            writer.WriteStartArray("previousQuarantineFolders");
            foreach (var folder in settings.PreviousQuarantineFolders)
            {
                writer.WriteStringValue(folder);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static AppSettings ReadObject(JsonElement root, AppSettings defaults, string systemDriveRoot, ILogger logger)
    {
        var result = defaults;
        var formers = new List<string>(defaults.PreviousQuarantineFolders);
        var seenFolders = new List<string>();

        foreach (var property in root.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case "schemaVersion":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version) || version != SchemaVersion)
                    {
                        logger.LogWarning("Settings: unexpected schema version {Value}; the fields are read as version {Version}.", value.GetRawText(), SchemaVersion);
                    }

                    break;
                case "theme":
                    result = TryEnum(value, Themes, out var theme) ? result with { Theme = theme } : Invalid(result, defaults, property, logger);
                    break;
                case "language":
                    result = TryEnum(value, Languages, out var language) ? result with { Language = language } : Invalid(result, defaults, property, logger);
                    break;
                case "autoRefresh":
                    result = TryBool(value, out var autoRefresh) ? result with { AutoRefresh = autoRefresh } : Invalid(result, defaults, property, logger);
                    break;
                case "showSystemComponents":
                    result = TryBool(value, out var showSystem) ? result with { ShowSystemComponents = showSystem } : Invalid(result, defaults, property, logger);
                    break;
                case "silentUninstall":
                    result = TryBool(value, out var silent) ? result with { SilentUninstall = silent } : Invalid(result, defaults, property, logger);
                    break;
                case "closeProcesses":
                    result = TryBool(value, out var close) ? result with { CloseProcesses = close } : Invalid(result, defaults, property, logger);
                    break;
                case "explorerMenuEnabled":
                    result = TryBool(value, out var menu) ? result with { ExplorerMenuEnabled = menu } : Invalid(result, defaults, property, logger);
                    break;
                case "showLowConfidence":
                    result = TryBool(value, out var low) ? result with { ShowLowConfidence = low } : Invalid(result, defaults, property, logger);
                    break;
                case "showOtherPrograms":
                    result = TryBool(value, out var others) ? result with { ShowOtherPrograms = others } : Invalid(result, defaults, property, logger);
                    break;
                case "checkUpdatesAutomatically":
                    result = TryBool(value, out var updates) ? result with { CheckUpdatesAutomatically = updates } : Invalid(result, defaults, property, logger);
                    break;
                case "lastUpdateCheckUtc":
                    result = value.ValueKind == JsonValueKind.Null ? result
                        : value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var lastCheck) ? result with { LastUpdateCheckUtc = lastCheck }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "skippedUpdateVersion":
                    result = value.ValueKind == JsonValueKind.Null ? result
                        : value.ValueKind == JsonValueKind.String ? result with { SkippedUpdateVersion = value.GetString() }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "quarantineRetentionDays":
                    result = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var days)
                             && days is >= AppSettings.MinRetentionDays and <= AppSettings.MaxRetentionDays
                        ? result with { QuarantineRetentionDays = days }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "useFileQuarantine":
                    result = TryBool(value, out var useQuarantine) ? result with { UseFileQuarantine = useQuarantine } : Invalid(result, defaults, property, logger);
                    break;
                case "permanentDeleteThresholdBytes":
                    result = TryLong(value, AppSettings.MinPermanentDeleteThresholdBytes, AppSettings.MaxPermanentDeleteThresholdBytes, out var threshold)
                        ? result with { PermanentDeleteThresholdBytes = threshold }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "quarantineLimitBytes":
                    result = TryLong(value, AppSettings.MinQuarantineLimitBytes, AppSettings.MaxQuarantineLimitBytes, out var limit)
                        ? result with { QuarantineLimitBytes = limit }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "quarantineFolder":
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        seenFolders.Add(value.GetString()!);
                    }

                    result = value.ValueKind == JsonValueKind.String
                             && QuarantineFolderRules.TryNormalizeCurrent(value.GetString(), systemDriveRoot, out var folder)
                        ? result with { QuarantineFolder = folder }
                        : Invalid(result, defaults, property, logger);
                    break;
                case "previousQuarantineFolders":
                    formers = ReadFormers(value, defaults, logger);
                    break;
                default:
                    // Unknown fields are ignored (FR-4).
                    break;
            }
        }

        // FR-9 / assumption 4: a quarantine folder value that did not become the current one (rejected, or overridden by a
        // repeated field) is not lost — as a previous folder it stays protected by S-03.
        foreach (var seen in seenFolders)
        {
            if (QuarantineFolderRules.TryNormalizeFormer(seen, out var former)
                && !former.Equals(result.QuarantineFolder, StringComparison.OrdinalIgnoreCase)
                && !formers.Contains(former, StringComparer.OrdinalIgnoreCase))
            {
                formers.Add(former);
            }
        }

        return result with { PreviousQuarantineFolders = new PathList(formers) };
    }

    private static List<string> ReadFormers(JsonElement value, AppSettings defaults, ILogger logger)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            logger.LogWarning("Settings: field {Field} is not a list; the default is used.", "previousQuarantineFolders");
            return [.. defaults.PreviousQuarantineFolders];
        }

        var formers = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && QuarantineFolderRules.TryNormalizeFormer(item.GetString(), out var path))
            {
                if (!formers.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    formers.Add(path);
                }
            }
            else
            {
                logger.LogWarning("Settings: previous quarantine folder {Value} is not an absolute path; it is dropped.", item.GetRawText());
            }
        }

        return formers;
    }

    private static AppSettings Invalid(AppSettings result, AppSettings defaults, JsonProperty property, ILogger logger)
    {
        logger.LogWarning("Settings: field {Field} has an invalid value {Value}; the default is used.", property.Name, property.Value.GetRawText());
        return property.Name switch
        {
            "theme" => result with { Theme = defaults.Theme },
            "language" => result with { Language = defaults.Language },
            "autoRefresh" => result with { AutoRefresh = defaults.AutoRefresh },
            "showSystemComponents" => result with { ShowSystemComponents = defaults.ShowSystemComponents },
            "silentUninstall" => result with { SilentUninstall = defaults.SilentUninstall },
            "closeProcesses" => result with { CloseProcesses = defaults.CloseProcesses },
            "explorerMenuEnabled" => result with { ExplorerMenuEnabled = defaults.ExplorerMenuEnabled },
            "showLowConfidence" => result with { ShowLowConfidence = defaults.ShowLowConfidence },
            "showOtherPrograms" => result with { ShowOtherPrograms = defaults.ShowOtherPrograms },
            "checkUpdatesAutomatically" => result with { CheckUpdatesAutomatically = defaults.CheckUpdatesAutomatically },
            "lastUpdateCheckUtc" => result with { LastUpdateCheckUtc = defaults.LastUpdateCheckUtc },
            "skippedUpdateVersion" => result with { SkippedUpdateVersion = defaults.SkippedUpdateVersion },
            "quarantineRetentionDays" => result with { QuarantineRetentionDays = defaults.QuarantineRetentionDays },
            "useFileQuarantine" => result with { UseFileQuarantine = defaults.UseFileQuarantine },
            "permanentDeleteThresholdBytes" => result with { PermanentDeleteThresholdBytes = defaults.PermanentDeleteThresholdBytes },
            "quarantineLimitBytes" => result with { QuarantineLimitBytes = defaults.QuarantineLimitBytes },
            "quarantineFolder" => result with { QuarantineFolder = defaults.QuarantineFolder },
            _ => result,
        };
    }

    private static bool TryEnum<T>(JsonElement value, Dictionary<string, T> names, out T result)
    {
        result = default!;
        return value.ValueKind == JsonValueKind.String && names.TryGetValue(value.GetString()!, out result!);
    }

    private static bool TryBool(JsonElement value, out bool result)
    {
        result = value.ValueKind == JsonValueKind.True;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private static bool TryLong(JsonElement value, long min, long max, out long result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out result) && result >= min && result <= max;
    }
}
