using System.Text;

namespace Uninstaller.Core.Anchors;

/// <summary>One word of a name: a maximal run of letters/digits (F-010 FR-4).</summary>
internal readonly record struct NameWord(int Start, int Length, int RuneCount, bool IsDigitsOnly);

/// <summary>
/// Word splitting (F-010 FR-4) over a span, without allocations. A word is a maximal run of <see cref="Rune.IsLetterOrDigit"/>;
/// anything else (incl. an invalid surrogate) separates words. Case never splits a word. Length is counted in runes.
/// </summary>
internal ref struct NameWords
{
    private readonly ReadOnlySpan<char> _text;
    private int _position;

    public NameWords(ReadOnlySpan<char> text)
    {
        _text = text;
        _position = 0;
        Current = default;
    }

    public NameWord Current { get; private set; }

    public readonly NameWords GetEnumerator() => this;

    public bool MoveNext()
    {
        var text = _text;
        while (_position < text.Length)
        {
            Rune.DecodeFromUtf16(text[_position..], out var rune, out var consumed);
            if (Rune.IsLetterOrDigit(rune))
            {
                break;
            }

            _position += consumed;
        }

        if (_position >= text.Length)
        {
            return false;
        }

        var start = _position;
        var runes = 0;
        var digitsOnly = true;
        while (_position < text.Length)
        {
            Rune.DecodeFromUtf16(text[_position..], out var rune, out var consumed);
            if (!Rune.IsLetterOrDigit(rune))
            {
                break;
            }

            runes++;
            digitsOnly &= Rune.IsDigit(rune);
            _position += consumed;
        }

        Current = new NameWord(start, _position - start, runes, digitsOnly);
        return true;
    }

    /// <summary>Trim + collapse whitespace runs to one space. Returns the input itself when nothing changes.</summary>
    public static ReadOnlySpan<char> CollapseWhitespace(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        var needsCollapse = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]) && (text[i] != ' ' || char.IsWhiteSpace(text[i + 1])))
            {
                needsCollapse = true;
                break;
            }
        }

        if (!needsCollapse)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Without whitespace, '-', '_', '.' (design §8 p.5): the same name written differently.</summary>
    public static string Compact(string name) => string.Concat(name.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '_' or '.')));

    public static int RuneCount(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }
}
