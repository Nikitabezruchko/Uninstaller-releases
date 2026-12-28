using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Reports;

/// <summary>What identifies the person and the computer (F-094 FR-4).</summary>
/// <param name="UserPaths">Profile folders, full paths (also the 8.3 form).</param>
/// <param name="UserNames">Account and profile folder names.</param>
/// <param name="OtherProfiles">Names of the other profile folders. Short names are masked only after "Users".</param>
public sealed record ReportIdentity(
    IReadOnlyList<string> UserPaths, IReadOnlyList<string> UserNames, string? ComputerName, string? UserSid,
    IReadOnlyList<string> OtherProfiles)
{
    private static readonly string[] SharedProfiles = ["Public", "Default", "Default User", "All Users", "desktop.ini"];

    /// <summary>Reads only. A part that cannot be determined is left out.</summary>
    public static ReportIdentity From(ISystemEnvironment environment, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(files);

        var paths = new List<string>();
        var names = new List<string>();
        var others = new List<string>();
        if (environment.GetKnownFolder(KnownFolder.UserProfile) is { } profile)
        {
            paths.Add(profile);
            names.Add(LastSegment(profile));
        }

        if (Variable(environment, "USERNAME") is { } user)
        {
            names.Add(user);
        }

        var profiles = environment.GetKnownFolder(KnownFolder.UserProfiles);
        if (profiles is not null)
        {
            // %TEMP% often holds the short (8.3) form of the profile folder.
            foreach (var variable in new[] { "TEMP", "TMP" })
            {
                if (Variable(environment, variable) is { } temp && temp.StartsWith(profiles + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    var folder = temp[(profiles.Length + 1)..].Split('\\')[0];
                    if (folder.Contains('~', StringComparison.Ordinal))
                    {
                        paths.Add(profiles + "\\" + folder);
                        names.Add(folder);
                    }
                }
            }

            try
            {
                others.AddRange(files.EnumerateDirectory(profiles)
                    .Where(e => e.IsDirectory && !SharedProfiles.Contains(e.Name, StringComparer.OrdinalIgnoreCase))
                    .Select(e => e.Name)
                    .Where(n => !names.Contains(n, StringComparer.OrdinalIgnoreCase)));
            }
            catch (SystemIoException)
            {
                // Only the own profile is masked then.
            }
        }

        string? sid = environment.CurrentUserSid;
        return new ReportIdentity(paths, names, Variable(environment, "COMPUTERNAME"), sid, others);
    }

    private static string? Variable(ISystemEnvironment environment, string name)
    {
        var token = "%" + name + "%";
        var value = environment.ExpandEnvironmentVariables(token);
        return value.Length == 0 || value.Equals(token, StringComparison.OrdinalIgnoreCase) ? null : value;
    }

    private static string LastSegment(string path) => path[(path.TrimEnd('\\').LastIndexOf('\\') + 1)..].TrimEnd('\\');
}

/// <summary>
/// F-094 FR-4: replaces the profile and user names with "&lt;user&gt;", the computer name with "&lt;pc&gt;", SIDs with "&lt;sid&gt;" and
/// passwords, keys and tokens with "&lt;secret&gt;", ignoring case, also in the escaped forms of JSON ("\\", "\uXXXX") and of URLs.
/// </summary>
public sealed class PersonalDataMasker
{
    /// <summary>Shorter names are replaced only as whole words, or ordinary text would be destroyed.</summary>
    private const int ShortName = 2;

    private const string Separator = @"(?:\\+u005c|\\+|/|%5C|%2F)";
    private const string Boundary = @"(?![\p{L}\p{N}_])";
    private const string Shared = @"(?!(?:Public|Default(?:(?:\x20|%20)User)?|All(?:\x20|%20)Users|desktop\.ini)(?:" + Separator + @"|[""'\s<>|:;,)]|$))";

    // The folder after "Users\", whoever it belongs to (also a deleted profile or an 8.3 name).
    private const string AfterUsers = @"(?<=(?:^|" + Separator + @"|[\s""'=(:])Users" + Separator + ")" + Shared;
    private const string Segment = @"(?:(?!\\|/|%5C|%2F)[^""'\r\n<>|:*?])+";

    // An argument, a property or a URL parameter whose name says that its value is secret.
    private const string SecretName =
        @"(?:(?:[A-Za-z0-9]+[-_.])*(?:" +
        // Words that mean a secret whatever is glued before them (SAPWD, SQLSVCPASSWORD).
        @"[A-Za-z0-9]*(?:password|passwd|pwd|secret|apikey|serial|pidkey|productkey)" +
        // Words that are a secret only on their own or after these (not "PublicKeyToken", "monkey", "bypass").
        @"|(?:client|access|auth|api|user|admin|db|license|licence|product|activation|refresh|private|install)?[-_]?" +
        @"(?:pass|token|key|license|licence|pin|auth|signature|sig)" +
        @")(?:[-_]?(?:key|code|number|word|token))?)";

    private const string DoubleQuotedContent = @"(?:\\[^\r\n]|[^""\\\r\n])*";
    private const string EscapedQuoteContent = @"(?:(?!(?<!\\)\k<quote>)[^""\r\n]|(?<=\\)"")*?";
    private const string Quoted = @"(?<quote>\\+"")" + EscapedQuoteContent +
        @"(?<!\\)\k<quote>|""" + DoubleQuotedContent + @"""|'[^'\r\n]*'";

    // Unquoted: up to a space or a quote; a password may hold "&", "<" or an apostrophe. A closing apostrophe of a log message
    // is followed by a space or punctuation.
    private const string Value = @"(?!<secret>)(?:" + Quoted + @"|(?:(?!\\+""|'(?=[\s.,;:)\]]|$))[^\s""])+)";

    private const string UrlValue = @"(?!<secret>)(?:(?!\\+"")[^\s""'&#])+";

    private static readonly Regex Secrets = new(
        string.Join(
            '|',
            // "--name value": only after a switch, or ordinary text would be destroyed.
            @"(?<keep>(?<![\p{L}\p{N}_\\/.-])(?:--|-|/)" + SecretName + @"(?:\s+(?![-/])|:))" + Value,
            // A parameter of a URL: the next one starts at "&".
            @"(?<keep>(?<=[?&])" + SecretName + @"=)" + UrlValue,
            // "name=value".
            @"(?<keep>(?<![A-Za-z0-9])" + SecretName + @"=)" + Value,
            // A JSON property.
            @"(?<keep>""" + SecretName + @"""\s*:\s*"")" + DoubleQuotedContent + @"(?="")",
            // A JSON property inside an already escaped string.
            @"(?<keep>(?<quote>\\+"")" + SecretName + @"\k<quote>\s*:\s*\k<quote>)" +
                EscapedQuoteContent + @"(?=(?<!\\)\k<quote>)",
            // "://user:password@host".
            @"(?<keep>://)[^\s/""'?#\\]+(?=@)"),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A quoted argument as a whole: the value may hold spaces.
    private static readonly Regex QuotedArgument = new(
        @"(?<keep>""(?:--|-|/)?" + SecretName + @"[=:])(?!\\*"")" + DoubleQuotedContent + @"(?="")|" +
        @"(?<keep>(?<quote>\\+"")(?:--|-|/)?" + SecretName + @"[=:])(?!\\*"")" +
            EscapedQuoteContent + @"(?=(?<!\\)\k<quote>)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly Regex _pattern;

    public PersonalDataMasker(ReportIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        // Alternatives in the order of priority: the longest first, so a path wins over the name inside it.
        var parts = new List<(int Length, string Pattern)>
        {
            // A segment followed by the rest of the path may hold spaces; the open-ended form comes after all the known names.
            (3000, AfterUsers + "(?<user>" + Segment + ")(?=" + Separator + ")"),
            (0, AfterUsers + @"(?<user>(?:(?!%5C|%2F)[^\\/""'\s<>|:*?;,()])+)"),

            // Any account SID (another user of this computer).
            (1500, @"(?<sid>S-1-(?:5-21|12-1)(?:-[0-9]+){3,4})"),
        };
        foreach (var path in identity.UserPaths.Where(p => p.Length > 3))
        {
            parts.Add((path.Length + 1000, "(?<user>" + Literal(path.TrimEnd('\\')) + Boundary + ")"));
        }

        foreach (var name in identity.UserNames.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            parts.Add((name.Length, "(?<user>" + Name(name) + ")"));
        }

        foreach (var name in identity.OtherProfiles.Where(n => n.Length > 0))
        {
            // Elevated under another account, "the other profile" is the person: masked outside of paths too.
            parts.Add((name.Length, name.Length > ShortName ? "(?<user>" + Whole(name) + ")" : "(?<=Users" + Separator + ")(?<user>" + Literal(name) + Boundary + ")"));
        }

        if (identity.ComputerName is { Length: > 0 } computer)
        {
            parts.Add((computer.Length, "(?<pc>" + Name(computer) + ")"));
        }

        if (identity.UserSid is { Length: > 0 } sid)
        {
            parts.Add((sid.Length + 2000, "(?<sid>" + Literal(sid) + "(?![0-9]))"));
        }

        _pattern = new Regex(
            string.Join('|', parts.OrderByDescending(p => p.Length).Select(p => p.Pattern)),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = QuotedArgument.Replace(text, "${keep}<secret>");
        text = Secrets.Replace(text, "${keep}<secret>");
        return _pattern.Replace(text, m => m.Groups["user"].Success ? "<user>" : m.Groups["pc"].Success ? "<pc>" : "<sid>");
    }

    private static string Whole(string name) => @"(?<![\p{L}\p{N}_])" + Literal(name) + Boundary;

    private static string Name(string name) => name.Length <= ShortName ? Whole(name) : Literal(name);

    /// <summary>The value itself, its JSON "\uXXXX" form and its URL "%XX" form.</summary>
    private static string Literal(string value)
    {
        var pattern = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value == '\\')
            {
                pattern.Append(Separator);
                continue;
            }

            var text = rune.ToString();
            if (rune.IsAscii && Rune.IsLetterOrDigit(rune))
            {
                pattern.Append(text);
                continue;
            }

            var cases = new[] { Rune.ToLowerInvariant(rune), Rune.ToUpperInvariant(rune) }.Distinct().ToList();
            pattern.Append("(?:").Append(Regex.Escape(text));
            foreach (var form in cases)
            {
                pattern.Append('|');
                foreach (var b in Encoding.UTF8.GetBytes(form.ToString()))
                {
                    pattern.Append(CultureInfo.InvariantCulture, $"%{b:x2}");
                }

                if (!rune.IsAscii)
                {
                    pattern.Append('|');
                    foreach (var unit in form.ToString())
                    {
                        pattern.Append(CultureInfo.InvariantCulture, $@"\\+u{(int)unit:x4}");
                    }
                }
            }

            pattern.Append(')');
        }

        return pattern.ToString();
    }
}
