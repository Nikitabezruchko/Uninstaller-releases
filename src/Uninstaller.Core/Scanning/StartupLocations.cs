using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Scanning;

/// <summary>The three kinds of Explorer\StartupApproved marks (F-034 FR-3).</summary>
internal enum StartupMarkKind
{
    /// <summary>...\StartupApproved\Run: the disable mark of a value of Run (the native view).</summary>
    Run,

    /// <summary>...\StartupApproved\Run32: the disable mark of a value of the 32-bit Run (WOW6432Node).</summary>
    Run32,

    /// <summary>...\StartupApproved\StartupFolder: the mark of a .lnk of a Startup folder (the name is the file name).</summary>
    StartupFolder,
}

/// <summary>
/// F-034: ONE definition of where startup entries and their StartupApproved marks live, how a command line is read and how a mark is
/// recognised. Used by the provider (scan), RemovalContent (re-check, FR-7), RemovalExecutor (order, pair) and RestoreExecutor (order),
/// so they cannot drift apart. Pure apart from the normalizer. Thread-safe.
/// </summary>
internal static partial class StartupLocations
{
    internal const string RunContainer = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunOnceContainer = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    internal const string ApprovedContainer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    private static readonly string[] CurrentVersion = ["Microsoft", "Windows", "CurrentVersion"];
    private static readonly string[] ApprovedTail = ["Microsoft", "Windows", "CurrentVersion", "Explorer", "StartupApproved"];

    /// <summary>The source key (a PHYSICAL sub key) of a mark kind in the hive; null for the Startup folder.</summary>
    public static string? SourceKeyOf(RegistryHive hive, StartupMarkKind kind)
    {
        var root = hive == RegistryHive.LocalMachine ? "SOFTWARE" : "Software";
        return kind switch
        {
            StartupMarkKind.Run => $@"{root}\Microsoft\Windows\CurrentVersion\Run",
            StartupMarkKind.Run32 => $@"{root}\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
            _ => null,
        };
    }

    /// <summary>The mark kind of a PHYSICAL key that is directly one of Run, Run32, StartupFolder under StartupApproved; else null.</summary>
    public static StartupMarkKind? MarkKindOf(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var s = key.Segments;
        if (s.Count != 2 + ApprovedTail.Length || !Same(s, 1, ApprovedTail))
        {
            return null;
        }

        var last = s[^1];
        return last.Equals("Run", StringComparison.OrdinalIgnoreCase) ? StartupMarkKind.Run
            : last.Equals("Run32", StringComparison.OrdinalIgnoreCase) ? StartupMarkKind.Run32
            : last.Equals("StartupFolder", StringComparison.OrdinalIgnoreCase) ? StartupMarkKind.StartupFolder
            : null;
    }

    /// <summary>The key is Run or RunOnce (native or WOW6432Node) — a value there is read as a command line.</summary>
    public static bool IsRunKey(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var s = key.Segments;
        var i = s.Count > 1 && s[1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        return s.Count == i + CurrentVersion.Length + 1 && Same(s, i, CurrentVersion)
            && (s[^1].Equals("Run", StringComparison.OrdinalIgnoreCase) || s[^1].Equals("RunOnce", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The mark kind of the finding's target when it is a value of a StartupApproved key; else null.</summary>
    public static StartupMarkKind? MarkKindOf(FindingTarget target) => target is RegistryValueTarget v ? MarkKindOf(v.Key) : null;

    /// <summary>
    /// FR-1: the ONE executable of a command line, or null. The value is REG_SZ (no '%': never expanded, S-19) or REG_EXPAND_SZ (expanded
    /// once; an unknown variable fails). A quoted start — the quoted text up to the closing quote, ending with ".exe", followed by the end
    /// or a space. Otherwise the first word, which must itself end with ".exe" and be the ONLY ".exe" word of the line, and the path
    /// (also after expansion) must have no space: a path with a space or a second ".exe" in the arguments is ambiguous and proves nothing.
    /// The result is an absolute normalized path.
    /// </summary>
    public static NormalizedPath? ExecutableOf(RegistryValue? value, PathNormalizer normalizer) => Parse(value, normalizer, null)?.Exe;

    /// <summary>S-06: every absolute path that the ARGUMENTS of the command mention (a quoted fragment, a word, or the part of a word from
    /// a drive letter on, as in "--path=C:\x"). They never prove ownership; they only go to the conflict check, so a command of a
    /// host program with the files of another installed program in its arguments is a conflict, not a find. Empty when not parsable.</summary>
    public static ImmutableArray<NormalizedPath> ArgumentPathsOf(RegistryValue? value, PathNormalizer normalizer,
        IFileSystem? associationFiles = null)
    {
        if (Parse(value, normalizer, associationFiles) is not { } parsed)
        {
            return [];
        }

        var result = new List<NormalizedPath>();
        var rest = parsed.Rest;
        for (var i = 0; i < rest.Length;)
        {
            if (rest[i] == ' ')
            {
                i++;
                continue;
            }

            string token;
            if (rest[i] == '"')
            {
                var close = rest.IndexOf('"', i + 1);
                var end = close < 0 ? rest.Length : close;
                token = rest[(i + 1)..end];
                i = close < 0 ? rest.Length : close + 1;
            }
            else
            {
                var end = rest.IndexOf(' ', i);
                end = end < 0 ? rest.Length : end;
                token = rest[i..end];
                i = end;
            }

            foreach (var piece in new[] { token, token.IndexOf(@":\", StringComparison.Ordinal) is var at and > 0 ? token[(at - 1)..] : string.Empty })
            {
                if (piece.Length > 0 && normalizer.Normalize(piece, PathInputKind.Text) is { IsSuccess: true } ok && !result.Contains(ok.Value))
                {
                    result.Add(ok.Value);
                }
            }
        }

        return [.. result];
    }

    /// <summary>F-036: the reading of the open command of a file association, where the shell placeholders (%1, %L, %*) are normal —
    /// but ONLY in the arguments; a '%' in the executable part (REG_SZ) still fails. Installers (electron-builder) write such a command
    /// without quotes although the path has spaces: the path up to the only ".exe" is accepted when Windows cannot read it shorter
    /// (no file at the part before any of its spaces, with or without ".exe" — else "C:\Program.exe" would run). The exe itself need not
    /// exist: the same reading is repeated after the uninstall.</summary>
    public static StartupCommand? ParseCommand(RegistryValue? value, PathNormalizer normalizer, IFileSystem files) => Parse(value, normalizer, files);

    private static StartupCommand? Parse(RegistryValue? value, PathNormalizer normalizer, IFileSystem? associationFiles)
    {
        var placeholders = associationFiles is not null;
        var (text, expandable) = value switch
        {
            RegistryStringValue s => (s.Value, false),
            RegistryExpandStringValue e => (e.Value, true),
            _ => (null, false),
        };
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || (!expandable && !placeholders && text.Contains('%', StringComparison.Ordinal)))
        {
            return null;
        }

        string candidate;
        string rest;
        var quoted = text[0] == '"';
        if (quoted)
        {
            var close = text.IndexOf('"', 1);
            if (close < 2 || (close + 1 < text.Length && text[close + 1] != ' '))
            {
                return null;
            }

            candidate = text[1..close].Trim();
            rest = text[(close + 1)..];
        }
        else if (associationFiles is not null)
        {
            var end = EndOfExe().Match(text) is { Success: true } found ? found.Index + found.Length : 0;
            candidate = text[..end];
            rest = text[end..];
            if (candidate.Contains('"', StringComparison.Ordinal) || rest.Contains(".exe", StringComparison.OrdinalIgnoreCase)
                || candidate.IndexOf(':', 2 < candidate.Length ? 2 : 0) >= 0 || SwitchOrScript().IsMatch(candidate)
                // Windows cuts the text as written: ".." would make the checked prefixes differ from the tried ones.
                || candidate.Split('\\', '/').Contains("..")
                || candidate.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) != candidate.Length - ".exe".Length)
            {
                return null;
            }
        }
        else
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            candidate = words[0];
            if (words.Skip(1).Any(w => w.Contains(".exe", StringComparison.OrdinalIgnoreCase) || w.Contains('"', StringComparison.Ordinal)))
            {
                return null;
            }

            rest = text[candidate.Length..];
        }

        if (!candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || (!expandable && candidate.Contains('%', StringComparison.Ordinal)))
        {
            return null;
        }

        var result = normalizer.Normalize(candidate, PathInputKind.Text);
        return result.IsSuccess && result.Value is { } exe
            && (quoted || !exe.Value.Contains(' ', StringComparison.Ordinal) || (associationFiles is not null && !ShorterReading(exe, associationFiles)))
                ? new StartupCommand(exe, rest)
                : null;
    }

    /// <summary>A file that Windows would start instead: the part of an unquoted path before one of its spaces. "Cannot tell" is yes.</summary>
    private static bool ShorterReading(NormalizedPath exe, IFileSystem files)
    {
        var path = exe.Value;
        for (var i = path.IndexOf(' ', StringComparison.Ordinal); i >= 0; i = path.IndexOf(' ', i + 1))
        {
            var prefix = path[..i].TrimEnd();
            foreach (var file in new[] { prefix, prefix + ".exe" })
            {
                try
                {
                    if (files.GetEntry(file) is { IsDirectory: false })
                    {
                        return true;
                    }
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
                {
                }
                catch (SystemIoException)
                {
                    return true;
                }
                catch (ArgumentException)
                {
                    return true; // the cut part is no valid path ("C:\a\.", "\\server"): cannot tell (review R5-1)
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"\.exe(?= |$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EndOfExe();

    /// <summary>A switch or a script inside an unquoted "path": the words after it are arguments of another program.</summary>
    [GeneratedRegex(@" [-/]\S|\.(com|bat|cmd) ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SwitchOrScript();

    /// <summary>FR-3: a mark Windows writes: REG_BINARY, at least 4 bytes, the first one 2/3 (or 6/7: with a 32-bit flag). Else not understood.</summary>
    public static bool IsMark(RegistryValueBytes? bytes) =>
        bytes is { TypeCode: 3, Data.Length: >= 4 } && bytes.Data[0] is 2 or 3 or 6 or 7;

    public static string Hex(RegistryValueBytes bytes) => $"{bytes.TypeCode}:{Convert.ToHexString(bytes.Data.AsSpan())}";

    /// <summary>The folder of the Startup .lnk of a hive scope (HKCU — the user's one, HKLM — all users).</summary>
    public static KnownFolder StartupFolderOf(RegistryHive hive) => hive == RegistryHive.LocalMachine ? KnownFolder.CommonStartup : KnownFolder.Startup;

    /// <summary>The restore side: the pair key of a quarantined item — "kind|name" of a mark or of its source — or null (not a startup item).
    /// The scope is ignored on purpose: a doubt only blocks more.</summary>
    public static (string Key, bool IsMark)? PairOf(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind == QuarantineItemKind.RegistryValue && item.ValueName is { } name && RegistryItemData.TryDecode(item.Data) is { } info)
        {
            var key = new RegistryPath(info.Hive, info.PhysicalSubKey, RegistryView.Registry64, info.PhysicalSubKey);
            if (MarkKindOf(key) is { } mark)
            {
                return ($"{mark}|{name.ToUpperInvariant()}", true);
            }

            var native = info.PhysicalSubKey.Equals(SourceKeyOf(info.Hive, StartupMarkKind.Run), StringComparison.OrdinalIgnoreCase);
            var wow = info.PhysicalSubKey.Equals(SourceKeyOf(info.Hive, StartupMarkKind.Run32), StringComparison.OrdinalIgnoreCase);
            return native || wow ? ($"{(native ? StartupMarkKind.Run : StartupMarkKind.Run32)}|{name.ToUpperInvariant()}", false) : null;
        }

        if (QuarantineLayout.IsFileSystemKind(item.Kind) && item.Source.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var parts = item.Source.Split('\\');
            return parts.Length >= 2 && parts[^2].Equals("Startup", StringComparison.OrdinalIgnoreCase)
                ? ($"{StartupMarkKind.StartupFolder}|{parts[^1].ToUpperInvariant()}", false)
                : null;
        }

        return null;
    }

    private static bool Same(IReadOnlyList<string> segments, int start, string[] expected)
    {
        if (segments.Count < start + expected.Length)
        {
            return false;
        }

        for (var n = 0; n < expected.Length; n++)
        {
            if (!segments[start + n].Equals(expected[n], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed record StartupCommand(NormalizedPath Exe, string Rest);
