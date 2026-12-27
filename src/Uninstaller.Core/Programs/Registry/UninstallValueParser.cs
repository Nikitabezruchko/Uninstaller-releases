using System.Globalization;
using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Registry;

/// <summary>Pure parsing of Uninstall values (F-016 FR-6…FR-11). No I/O.</summary>
internal static class UninstallValueParser
{
    private static readonly string[] DateFormats = ["yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd"];

    /// <summary>Cut at the first NUL, drop other control characters, collapse runs of CR/LF/TAB into one space, trim. Empty = null.</summary>
    public static string? Clean(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var nul = raw.IndexOf('\0', StringComparison.Ordinal);
        var text = nul >= 0 ? raw.AsSpan(0, nul) : raw.AsSpan();
        var builder = new StringBuilder(text.Length);
        var inBreak = false;
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t')
            {
                if (!inBreak)
                {
                    builder.Append(' ');
                    inBreak = true;
                }

                continue;
            }

            inBreak = false;
            if (!char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    /// <summary>REG_SZ / REG_EXPAND_SZ only; cleaned; expandable ones are marked and never expanded.</summary>
    public static RegText? ReadText(RegistryValue? value, bool stripQuotes = false)
    {
        var (raw, expandable) = value switch
        {
            RegistryStringValue s => (s.Value, false),
            RegistryExpandStringValue e => (e.Value, true),
            _ => ((string?)null, false),
        };
        var cleaned = Clean(raw);
        if (cleaned is not null && stripQuotes)
        {
            cleaned = StripEnclosingQuotes(cleaned);
        }

        return cleaned is null ? null : new RegText(cleaned, expandable);
    }

    public static string? ReadString(RegistryValue? value) => ReadText(value)?.Value;

    /// <summary>DWORD, QWORD (up to long.MaxValue) or a REG_SZ of decimal digits only; otherwise null.</summary>
    public static long? ReadNumber(RegistryValue? value)
    {
        switch (value)
        {
            case RegistryDWordValue d:
                return d.Value;
            case RegistryQWordValue q:
                return q.Value <= long.MaxValue ? (long)q.Value : null;
            case RegistryStringValue s:
                var text = Clean(s.Value);
                return text is not null && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            default:
                return null;
        }
    }

    /// <summary>A flag is set only when the number is exactly 1.</summary>
    public static bool ReadFlag(RegistryValue? value) => ReadNumber(value) == 1;

    /// <summary>SystemComponent (S-15, P-07 safety O-5): any number other than 0 sets the flag — the safe side for rare values like 2.</summary>
    public static bool ReadNonZeroFlag(RegistryValue? value) => ReadNumber(value) is { } number && number != 0;

    /// <summary>EstimatedSize (KB) &gt; 0 → bytes; otherwise (or on overflow) null.</summary>
    public static long? SizeBytes(long? estimatedSizeKb) =>
        estimatedSizeKb is > 0 and <= long.MaxValue / 1024 ? estimatedSizeKb * 1024 : null;

    /// <summary>DisplayVersion, else "Major.Minor" (Minor defaults to 0) from VersionMajor/VersionMinor.</summary>
    public static string? Version(string? displayVersion, long? major, long? minor) =>
        displayVersion ?? (major is >= 0 ? string.Create(CultureInfo.InvariantCulture, $"{major}.{(minor is >= 0 ? minor : 0)}") : null);

    /// <summary>Three exact formats, range [1990-01-01, maxDate]; anything else is null (ambiguous formats are never guessed).</summary>
    public static DateOnly? ParseInstallDate(string? text, DateOnly maxDate) =>
        text is not null
        && DateOnly.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        && date >= new DateOnly(1990, 1, 1)
        && date <= maxDate
            ? date
            : null;

    private static string? StripEnclosingQuotes(string text)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            var inner = text[1..^1].Trim();
            return inner.Length == 0 ? null : inner;
        }

        return text;
    }
}
