using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Safety;

/// <summary>Why a path matched a protected location, and which one.</summary>
internal readonly record struct ProtectedMatch(SafetyReason Reason, string Subject);

/// <summary>
/// Snapshot of <see cref="ProtectedLocations"/> for the current environment: concrete normalized paths + "on every volume"
/// patterns. Immutable, thread-safe. If a required known folder cannot be determined or normalized, the snapshot is faulty
/// (<see cref="MissingRequired"/>) and every file target must be rejected (FR-14).
/// </summary>
internal sealed class ProtectedPathSet
{
    private readonly IReadOnlyList<(NormalizedPath Path, ProtectionScope Scope)> _paths;
    private readonly IReadOnlyList<(string[] Pattern, ProtectionScope Scope)> _patterns;

    private ProtectedPathSet(
        IReadOnlyList<(NormalizedPath, ProtectionScope)> paths,
        IReadOnlyList<(string[], ProtectionScope)> patterns,
        string? missingRequired)
    {
        _paths = paths;
        _patterns = patterns;
        MissingRequired = missingRequired;
    }

    /// <summary>Name of a required known folder that cannot be determined; null when the snapshot is usable.</summary>
    public string? MissingRequired { get; }

    /// <param name="include">The rows of the table to take; null — all (the guard).</param>
    public static ProtectedPathSet Build(ISystemEnvironment environment, PathNormalizer normalizer,
        Func<ProtectedLocation, bool>? include = null)
    {
        var paths = new List<(NormalizedPath, ProtectionScope)>();
        var patterns = new List<(string[], ProtectionScope)>();
        string? missing = null;
        foreach (var location in include is null ? ProtectedLocations.All : ProtectedLocations.All.Where(include))
        {
            if (location.Base is not { } folder)
            {
                patterns.Add((location.Relative!.Split('\\'), location.Scope));
                continue;
            }

            var actual = environment.GetKnownFolder(folder);
            var normalized = actual is null
                ? null
                : normalizer.Normalize(location.Relative is null ? actual : $@"{actual.TrimEnd('\\')}\{location.Relative}", PathInputKind.Literal).Value;
            if (normalized is null)
            {
                if (location.Required)
                {
                    missing ??= folder.ToString();
                }

                continue;
            }

            paths.Add((normalized, location.Scope));
        }

        return new ProtectedPathSet(paths, patterns, missing);
    }

    /// <summary>
    /// The target equals or is an ancestor of a protected location, or is a direct child of a ChildrenOf location —
    /// ProtectedFolder; inside a Tree location — InsideProtectedFolder; otherwise null. Volume roots and the marker are the
    /// rule's business. <paramref name="exemptRootDollarFolder"/> skips ONLY the "$*" volume-root row (F-008 FR-23: the default
    /// quarantine folder %SystemDrive%\$UninstallerQuarantine); every other row still applies.
    /// </summary>
    public ProtectedMatch? Match(NormalizedPath target, bool exemptRootDollarFolder = false)
    {
        foreach (var (path, scope) in _paths)
        {
            if (target.Equals(path) || target.IsAncestorOf(path) || (scope == ProtectionScope.ChildrenOf && path.Equals(target.Parent)))
            {
                return new ProtectedMatch(SafetyReason.ProtectedFolder, path.Value);
            }
        }

        var segments = target.Segments;
        foreach (var (pattern, scope) in _patterns)
        {
            if (exemptRootDollarFolder && IsRootDollarPattern(pattern))
            {
                continue;
            }

            var covered = segments.Count <= pattern.Length
                || (scope == ProtectionScope.ChildrenOf && segments.Count == pattern.Length + 1);
            if (covered && PrefixMatches(segments, pattern, Math.Min(segments.Count, pattern.Length)))
            {
                return new ProtectedMatch(SafetyReason.ProtectedFolder, Subject(target, pattern));
            }
        }

        foreach (var (path, scope) in _paths)
        {
            if (scope == ProtectionScope.Tree && target.IsDescendantOf(path))
            {
                return new ProtectedMatch(SafetyReason.InsideProtectedFolder, path.Value);
            }
        }

        foreach (var (pattern, scope) in _patterns)
        {
            if (exemptRootDollarFolder && IsRootDollarPattern(pattern))
            {
                continue;
            }

            if (scope == ProtectionScope.Tree && segments.Count > pattern.Length && PrefixMatches(segments, pattern, pattern.Length))
            {
                return new ProtectedMatch(SafetyReason.InsideProtectedFolder, Subject(target, pattern));
            }
        }

        return null;
    }

    private static bool IsRootDollarPattern(string[] pattern) =>
        pattern.Length == 1 && pattern[0] == ProtectedLocations.AnyDollarSegment;

    private static bool IsPrefixSegment(string segment) => segment.EndsWith('*');

    private static bool PrefixMatches(IReadOnlyList<string> segments, string[] pattern, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var expected = pattern[i];
            var matches = IsPrefixSegment(expected)
                ? segments[i].AsSpan().StartsWith(expected.AsSpan(0, expected.Length - 1), StringComparison.OrdinalIgnoreCase)
                : segments[i].Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (!matches)
            {
                return false;
            }
        }

        return true;
    }

    private static string Subject(NormalizedPath target, string[] pattern)
    {
        var shown = pattern.Select((p, i) => IsPrefixSegment(p) && i < target.Segments.Count ? target.Segments[i] : p);
        return target.IsUnc ? $@"{target.RootValue}\{string.Join('\\', shown)}" : target.RootValue + string.Join('\\', shown);
    }
}

/// <summary>Quarantine folders of a settings snapshot, normalized (FR-10, FR-11). Unusable values are listed for the warning.</summary>
internal sealed record QuarantineFolders(IReadOnlyList<NormalizedPath> Folders, IReadOnlyList<string> Unusable)
{
    /// <summary>FR-10, FR-11: current + previous folders (Text input), deduplicated. Empty or unusable values go to <see cref="Unusable"/>.
    /// Shared by the guard and the anchor path policy of F-027 (one source of the quarantine folders).</summary>
    public static QuarantineFolders Build(AppSettings snapshot, PathNormalizer normalizer)
    {
        var folders = new List<NormalizedPath>();
        var unusable = new List<string>();
        foreach (var raw in (string?[])[snapshot.QuarantineFolder, .. snapshot.PreviousQuarantineFolders])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                unusable.Add(raw ?? string.Empty);
                continue;
            }

            var normalized = normalizer.Normalize(raw, PathInputKind.Text);
            if (normalized.IsSuccess)
            {
                if (!folders.Contains(normalized.Value))
                {
                    folders.Add(normalized.Value);
                }
            }
            else
            {
                unusable.Add(raw);
            }
        }

        return new QuarantineFolders(folders, unusable);
    }
}
