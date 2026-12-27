namespace Uninstaller.Core.Programs.Inspect;

/// <summary>F-025 FR-6: the publisher site of a program. The single place that decides what may be opened as a web address (S-19):
/// only absolute http/https. Values of the registry are never run as files.</summary>
public static class PublisherUrl
{
    private const int MaxLength = 2048;

    /// <summary>The first non-empty of UrlInfoAbout / HelpLink / UrlUpdateInfo, validated; if it is not valid — null (the next ones are not tried).</summary>
    public static Uri? From(ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (var candidate in new[] { data.UrlInfoAbout, data.HelpLink, data.UrlUpdateInfo })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return Validate(candidate);
            }
        }

        return null;
    }

    public static Uri? Validate(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var s = text.Trim();
        if (s.Length == 0 || s.Length > MaxLength || s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        if (Uri.TryCreate(s, UriKind.Absolute, out var absolute) && s.Contains("://", StringComparison.Ordinal))
        {
            return IsWeb(absolute) ? absolute : null;
        }

        if (s.Contains(':', StringComparison.Ordinal) || s.Contains('\\', StringComparison.Ordinal))
        {
            return null; // "javascript:…", "ms-settings:", "C:\…", UNC
        }

        var slash = s.IndexOfAny(['/', '?', '#']);
        var host = slash < 0 ? s : s[..slash];
        if (!LooksLikeHost(host))
        {
            return null;
        }

        return Uri.TryCreate("https://" + s, UriKind.Absolute, out var guessed) && IsWeb(guessed) ? guessed : null;
    }

    private static bool IsWeb(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    private static bool LooksLikeHost(string host)
    {
        if (host.Length == 0 || !host.Contains('.', StringComparison.Ordinal) || host.StartsWith('.') || host.EndsWith('.'))
        {
            return false;
        }

        return host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') && !host.Contains("..", StringComparison.Ordinal);
    }
}
