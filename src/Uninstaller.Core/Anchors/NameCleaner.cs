namespace Uninstaller.Core.Anchors;

/// <summary>
/// Clean program and publisher names (F-010 FR-1, FR-2). Pure, culture-independent, linear: trailing parts are taken off the end
/// of a span, right to left, while something is removed; a removal that would leave nothing is not done.
/// </summary>
public static class NameCleaner
{
    private static readonly string[] BitnessWords = ["x64", "x86", "64-bit", "32-bit"];

    // FR-2, compared without dots ("S.A." ≡ "SA", "Inc." ≡ "Inc").
    private static readonly HashSet<string> LegalForms = new(
        ["Inc", "LLC", "Ltd", "Limited", "Corp", "Corporation", "Co", "GmbH", "AG", "SA", "SAS", "BV", "Pty", "Oy", "AB", "ООО", "АО"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>FR-1: without a trailing version, parenthesized qualifiers and bitness words; whitespace collapsed. null → "".</summary>
    public static string CleanProgramName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return string.Empty;
        }

        var text = displayName.AsSpan().Trim();
        while (TryStripParentheses(text, out var rest) || TryStripVersionOrBitness(text, out rest))
        {
            text = rest;
        }

        return NameWords.CollapseWhitespace(text).ToString();
    }

    /// <summary>FR-2: without trailing legal forms and the commas/dots before them; whitespace collapsed. null → "".</summary>
    public static string CleanPublisherName(string? publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher))
        {
            return string.Empty;
        }

        var text = TrimPublisherEnd(publisher.AsSpan().Trim());
        while (true)
        {
            var separator = text.LastIndexOfAny(' ', ',');
            if (separator <= 0 || !IsLegalForm(text[(separator + 1)..]))
            {
                break;
            }

            var rest = TrimPublisherEnd(text[..separator]);
            if (rest.IsEmpty)
            {
                break;
            }

            text = rest;
        }

        return NameWords.CollapseWhitespace(text).ToString();
    }

    /// <summary>(a) "(…)" at the end without nested parentheses, preceded by whitespace.</summary>
    private static bool TryStripParentheses(ReadOnlySpan<char> text, out ReadOnlySpan<char> rest)
    {
        rest = default;
        if (text.Length < 2 || text[^1] != ')')
        {
            return false;
        }

        var open = text[..^1].LastIndexOfAny('(', ')');
        if (open <= 0 || text[open] != '(' || !char.IsWhiteSpace(text[open - 1]))
        {
            return false;
        }

        rest = text[..open].TrimEnd();
        return !rest.IsEmpty;
    }

    /// <summary>(b), (c): removes the last whitespace-separated word if it is a version/bitness and something remains before it.</summary>
    private static bool TryStripVersionOrBitness(ReadOnlySpan<char> text, out ReadOnlySpan<char> rest)
    {
        rest = default;
        var separator = LastWhitespace(text);
        if (separator <= 0 || !IsVersionOrBitness(text[(separator + 1)..]))
        {
            return false;
        }

        rest = text[..separator].TrimEnd();
        return !rest.IsEmpty;
    }

    /// <summary>(b) v?\d+(\.\d+)+ or v\d+ (ASCII digits); (c) a bitness word.</summary>
    private static bool IsVersionOrBitness(ReadOnlySpan<char> word)
    {
        foreach (var bitness in BitnessWords)
        {
            if (word.Equals(bitness.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var span = word;
        var hasV = span.Length > 0 && (span[0] == 'v' || span[0] == 'V');
        if (hasV)
        {
            span = span[1..];
        }

        var groups = 0;
        var digitsInGroup = 0;
        foreach (var c in span)
        {
            if (char.IsAsciiDigit(c))
            {
                digitsInGroup++;
            }
            else if (c == '.' && digitsInGroup > 0)
            {
                groups++;
                digitsInGroup = 0;
            }
            else
            {
                return false;
            }
        }

        if (digitsInGroup == 0)
        {
            return false;
        }

        groups++;
        return groups >= 2 || hasV;
    }

    private static int LastWhitespace(ReadOnlySpan<char> text)
    {
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static ReadOnlySpan<char> TrimPublisherEnd(ReadOnlySpan<char> text)
    {
        var end = text.Length;
        while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || text[end - 1] == ','))
        {
            end--;
        }

        return text[..end];
    }

    private static bool IsLegalForm(ReadOnlySpan<char> word)
    {
        Span<char> buffer = stackalloc char[16];
        var length = 0;
        foreach (var c in word)
        {
            if (c == '.')
            {
                continue;
            }

            if (length == buffer.Length)
            {
                return false;
            }

            buffer[length++] = c;
        }

        return length > 0 && LegalForms.GetAlternateLookup<ReadOnlySpan<char>>().Contains(buffer[..length]);
    }
}
