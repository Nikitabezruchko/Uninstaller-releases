using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-068 FR-3 (S-03, S-13, S-19): may the folder from a manifest be the InstallLocation of a game. Absolute, normalized, not protected,
/// no '.'/'..' segments, STRICTLY inside a library/data root of the launcher unless it is the game's own folder; a link is followed and its
/// target must pass the same checks. A folder on a volume that is not present is not touched (FR-7).
/// </summary>
public sealed class LauncherPathChecker(PathNormalizer normalizer, ISystemEnvironment environment, IFileSystem files, ISettingsStore settings, ILogger<LauncherPathChecker> log)
{
    internal AnchorPathPolicy CreatePolicy() => AnchorPathPolicy.Create(environment, normalizer, settings.Current, log);

    internal NormalizedPath? NormalizeRoot(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : normalizer.Normalize(raw, PathInputKind.Text).Value;

    /// <summary>The single folder name used instead of a volume root: letters, digits, '-', '_', '.', ' '; otherwise the launcher id.</summary>
    public static string ServiceFolder(string name, string launcherId) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ') && name.Trim('.', ' ').Length > 0
            ? name
            : launcherId;

    /// <summary>R1-2: a library/data root exactly as the roots holder registers it (a volume root becomes the service folder),
    /// and only if it passes the S-03 policy. Otherwise null: it cannot make a game folder "inside the library".</summary>
    internal NormalizedPath? NormalizeLibrary(string? raw, string serviceFolder, string launcherId, AnchorPathPolicy policy)
    {
        var path = NormalizeRoot(raw);
        if (path is { IsVolumeRoot: true })
        {
            path = normalizer.Normalize(path.Value.TrimEnd('\\') + @"\" + ServiceFolder(serviceFolder, launcherId), PathInputKind.Literal).Value;
        }

        return path is not null && policy.Check(path, RootKind.Foreign) is null ? path : null;
    }

    /// <summary>The normalized folder, or null (with a diagnostic log) if it may not be an InstallLocation.</summary>
    internal NormalizedPath? AcceptGameFolder(string gameId, string? raw, bool isOwn, IReadOnlyList<NormalizedPath> libraries, AnchorPathPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Split('\\', '/').Any(s => s is "." or ".."))
        {
            return Refuse(gameId, raw, "empty or not normalized");
        }

        var result = normalizer.Normalize(raw, PathInputKind.Text);
        if (!result.IsSuccess)
        {
            return Refuse(gameId, raw, $"S-19, {result.Reason}");
        }

        var path = result.Value;
        if (policy.Check(path, RootKind.Target) is { } why)
        {
            return Refuse(gameId, raw, why);
        }

        if (!isOwn && !libraries.Any(path.IsDescendantOf))
        {
            return Refuse(gameId, raw, "not strictly inside a library of the launcher");
        }

        if (environment.GetVolumeForPath(path.Value) is null)
        {
            return path; // FR-7: the volume is not here, nothing to ask it
        }

        FileSystemEntry? entry;
        try
        {
            entry = files.GetEntry(path.Value);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Launcher game {Game}: link state of '{Path}' is unknown ({Kind}); no InstallLocation.", gameId, path, e.Kind);
            return null;
        }

        if (entry?.ReparsePoint is not { } link)
        {
            return path;
        }

        // S-13: a link is never an InstallLocation unless it is a junction/symlink with an absolute target that passes the same checks.
        if (link is not { Kind: ReparsePointKind.Junction or ReparsePointKind.SymbolicLink, Target: { } target })
        {
            return Refuse(gameId, raw, "S-13, unreadable link");
        }

        var resolved = normalizer.Normalize(target, PathInputKind.Literal);
        if (!resolved.IsSuccess || policy.Check(resolved.Value, RootKind.Target) is not null
            || (!isOwn && !libraries.Any(resolved.Value.IsDescendantOf)))
        {
            return Refuse(gameId, raw, $"S-13, the link points to '{target}'");
        }

        return path;
    }

    private NormalizedPath? Refuse(string gameId, string? raw, string reason)
    {
        log.LogInformation("Launcher game {Game}: folder '{Folder}' is not an InstallLocation ({Reason}).", gameId, raw, reason);
        return null;
    }
}
