using System.Text;

namespace Uninstaller.Core.Programs.Store;

/// <summary>The CN= value of a certificate subject such as "CN=Contoso, O=Contoso, C=US" (F-019 FR-5). Hand-written scanner, no Regex.</summary>
public static class CertificateSubject
{
    public static string? CommonName(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var i = 0;
        while (i < subject.Length)
        {
            while (i < subject.Length && subject[i] == ' ')
            {
                i++;
            }

            var isCn = string.Compare(subject, i, "CN=", 0, 3, StringComparison.OrdinalIgnoreCase) == 0;
            var value = ReadValue(subject, isCn ? i + 3 : IndexAfterEquals(subject, i), out var next);
            if (isCn)
            {
                var trimmed = value.Trim();
                return trimmed.Length == 0 ? null : trimmed;
            }

            i = next;
        }

        return null;
    }

    private static int IndexAfterEquals(string text, int from)
    {
        var eq = text.IndexOf('=', from);
        return eq < 0 ? text.Length : eq + 1;
    }

    /// <summary>Reads up to the next comma outside quotes ("" inside quotes is a quote); <paramref name="next"/> is after that comma.</summary>
    private static string ReadValue(string text, int start, out int next)
    {
        var sb = new StringBuilder();
        var i = start;
        var quoted = false;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                if (quoted && i + 1 < text.Length && text[i + 1] == '"')
                {
                    sb.Append('"');
                    i += 2;
                    continue;
                }

                quoted = !quoted;
            }
            else if (c == ',' && !quoted)
            {
                i++;
                break;
            }
            else
            {
                sb.Append(c);
            }

            i++;
        }

        next = i;
        return sb.ToString();
    }
}
