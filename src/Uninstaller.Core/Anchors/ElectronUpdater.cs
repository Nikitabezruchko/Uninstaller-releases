using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Anchors;

/// <summary>What <c>resources\app-update.yml</c> of a root says about the updater cache folder.</summary>
internal enum UpdaterState
{
    /// <summary>No such file, or a readable file that never mentions the key.</summary>
    None,

    /// <summary>Exactly one plain folder name.</summary>
    Declared,

    /// <summary>Unreadable or not understood. NOT the same as <see cref="None"/>: another program may use the folder (S-06).</summary>
    Unknown,
}

internal readonly record struct UpdaterDeclaration(UpdaterState State, string Folder = "");

/// <summary>What was seen in one trusted root of a target before the uninstall. <see cref="IsElectron"/>: it has <c>resources\app.asar</c>.</summary>
internal sealed record UpdaterRoot(UpdaterDeclaration Declaration, bool IsElectron, string Root)
{
    public const string AnchorKind = "ElectronUpdater";

    public ExtraAnchor ToAnchor() => new(AnchorKind, $"{Declaration.State};{Declaration.Folder};{(IsElectron ? 1 : 0)};{Root}");

    public static UpdaterRoot? TryParse(ExtraAnchor anchor) =>
        anchor.Kind == AnchorKind
        && anchor.Value.Split(';', 4) is [var state, var folder, var electron, var root]
        && Enum.TryParse<UpdaterState>(state, out var parsed)
            ? new(new(parsed, folder), electron == "1", root)
            : null;
}

/// <summary>
/// F-029 FR-1a: electron-builder programs keep an installer in %LocalAppData%\&lt;name&gt;-updater; <c>resources\app-update.yml</c>, when
/// present, names it (<c>updaterCacheDirName</c>). The file is UNTRUSTED data: only one plain folder name is accepted, never a path.
/// Read-only.
/// </summary>
internal static partial class ElectronUpdater
{
    public const string Suffix = "-updater";

    private const string Key = "updaterCacheDirName";
    private const long MaxLength = 64 * 1024;
    private const int MaxNameLength = 100;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static UpdaterDeclaration Read(IFileSystem fileSystem, string root, ILogger log)
    {
        var path = root.TrimEnd('\\') + @"\resources\app-update.yml";
        var unknown = new UpdaterDeclaration(UpdaterState.Unknown);
        try
        {
            if (fileSystem.GetEntry(path) is not { } entry)
            {
                return default;
            }

            if (entry.IsDirectory || entry.IsReparsePoint || entry.Length > MaxLength)
            {
                return unknown;
            }

            var text = StrictUtf8.GetString(fileSystem.ReadAllBytes(path)).TrimStart('\uFEFF');
            if (text.Contains('\0', StringComparison.Ordinal))
            {
                return unknown;
            }

            var lines = text.Split('\n').Where(l => l.Contains(Key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (lines.Count == 0)
            {
                return default;
            }

            var match = lines.Count == 1 ? Declaration().Match(lines[0].TrimEnd('\r')) : Match.Empty;
            var name = match.Success ? match.Groups["name"].Value : "";
            return IsPlainName(name) ? new(UpdaterState.Declared, name) : unknown;
        }
        catch (DecoderFallbackException)
        {
            return unknown;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return default;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Electron updater: '{Path}' cannot be read ({Kind}).", path, e.Kind);
            return unknown;
        }
    }

    /// <summary>A plain name of an updater folder: ends in "-updater".</summary>
    public static bool IsUpdaterFolderName(string name) =>
        IsPlainName(name) && name.Length > Suffix.Length && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The part of a declared name before "-updater" must be a word of the program's own name, or, for an npm scoped
    /// package, start with its full name (<see cref="IsScopedNameOf"/>).</summary>
    public static bool NamesProgram(NameProfile program, string folder)
    {
        var match = program.Match(folder[..^Suffix.Length], NameSubject.Directory);
        return match.Kind == NameMatchKind.ExactProgramName
            || (match.Kind == NameMatchKind.Token && match.MatchedTokens.Any(t => program.ProgramTokens.Contains(t, StringComparer.OrdinalIgnoreCase)))
            || IsScopedNameOf(program, folder);
    }

    /// <summary>electron-builder drops the "/" of a scoped package ("@joplin/app-desktop" → "@joplinapp-desktop-updater"), so the word
    /// boundary after the program name is lost: only for a name with "@", the FULL program name may be its beginning.</summary>
    public static bool IsScopedNameOf(NameProfile program, string folder) =>
        program.ExactName is { } name && StartsScopedName(name, folder);

    /// <summary><paramref name="name"/>, at least 4 runes without separators, is the beginning of a scoped folder name.</summary>
    public static bool StartsScopedName(string name, string folder) =>
        folder.StartsWith('@') && folder.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
        && NameWords.Compact(name) is var compact && NameWords.RuneCount(compact) >= 4
        && NameWords.Compact(folder[1..^Suffix.Length]).StartsWith(compact, StringComparison.OrdinalIgnoreCase);

    private static bool IsPlainName(string name) =>
        name.Length <= MaxNameLength && PlainName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    [GeneratedRegex("""^updaterCacheDirName:[ \t]*(?<quote>["']?)(?<name>[^"']*?)\k<quote>[ \t]*$""")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"^@?[\p{L}\p{N}](?:[\p{L}\p{N}._@ -]*[\p{L}\p{N}_@-])?\z")]
    private static partial Regex PlainName();
}
