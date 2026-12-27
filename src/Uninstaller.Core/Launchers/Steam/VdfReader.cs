using System.Text;

namespace Uninstaller.Core.Launchers.Steam;

/// <summary>A node of a Valve text file (VDF/ACF): either a string value or a list of key/node pairs.</summary>
internal sealed class VdfNode
{
    public string? Value { get; init; }

    public List<(string Key, VdfNode Node)> Children { get; } = [];

    /// <summary>The string value of the first child with this key (case-insensitive), or null.</summary>
    public string? GetString(string key) => Get(key)?.Value;

    public VdfNode? Get(string key)
    {
        foreach (var (k, node) in Children)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
        }

        return null;
    }
}

/// <param name="Root">A synthetic root holding the top-level pairs.</param>
/// <param name="Complete">False when the text ended inside a block or a string (what was read before is kept).</param>
internal sealed record VdfParseResult(VdfNode Root, bool Complete);

/// <summary>
/// Minimal tolerant reader of Valve text files (F-063 FR-2, FR-3). Never throws on malformed text: a truncated or broken file
/// returns the part that was read completely and <c>Complete = false</c>. Reads text only; nothing here touches the system.
/// </summary>
internal static class VdfReader
{
    private const int MaxDepth = 16;

    public static VdfParseResult Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var root = new VdfNode();
        var position = 0;
        var complete = ParseBlock(text, ref position, root, 0, topLevel: true);
        return new VdfParseResult(root, complete);
    }

    private static bool ParseBlock(string text, ref int position, VdfNode into, int depth, bool topLevel)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        while (true)
        {
            var key = NextToken(text, ref position, out var kind);
            switch (kind)
            {
                case Token.End:
                    return topLevel;
                case Token.Close:
                    if (topLevel)
                    {
                        return false; // an unbalanced '}'
                    }

                    return true;
                case Token.Open:
                    return false; // a block without a key
                case Token.Broken:
                    return false;
            }

            var next = NextToken(text, ref position, out var nextKind);
            switch (nextKind)
            {
                case Token.Text:
                    into.Children.Add((key!, new VdfNode { Value = next }));
                    break;
                case Token.Open:
                    var child = new VdfNode();
                    into.Children.Add((key!, child));
                    if (!ParseBlock(text, ref position, child, depth + 1, topLevel: false))
                    {
                        return false;
                    }

                    break;
                default:
                    return false; // the value is missing: the text is cut
            }
        }
    }

    private enum Token
    {
        Text,
        Open,
        Close,
        End,
        Broken,
    }

    private static string? NextToken(string text, ref int position, out Token kind)
    {
        while (position < text.Length)
        {
            var c = text[position];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                position++;
            }
            else if (c == '/' && position + 1 < text.Length && text[position + 1] == '/')
            {
                while (position < text.Length && text[position] != '\n')
                {
                    position++;
                }
            }
            else
            {
                break;
            }
        }

        if (position >= text.Length)
        {
            kind = Token.End;
            return null;
        }

        switch (text[position])
        {
            case '{':
                position++;
                kind = Token.Open;
                return null;
            case '}':
                position++;
                kind = Token.Close;
                return null;
            case '"':
                return ReadQuoted(text, ref position, out kind);
            default:
                kind = Token.Broken; // unquoted tokens are not used by the files we read
                return null;
        }
    }

    private static string? ReadQuoted(string text, ref int position, out Token kind)
    {
        position++; // the opening quote
        var sb = new StringBuilder();
        while (position < text.Length)
        {
            var c = text[position++];
            if (c == '"')
            {
                kind = Token.Text;
                return sb.ToString();
            }

            if (c == '\\' && position < text.Length)
            {
                var escaped = text[position++];
                switch (escaped)
                {
                    case '\\' or '"':
                        sb.Append(escaped);
                        break;
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    default:
                        sb.Append('\\').Append(escaped); // not an escape of the format: kept as written
                        break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        kind = Token.Broken; // the text ended inside a string
        return null;
    }
}
