using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Anchors;

/// <summary>Which FR-7 checks apply to a root.</summary>
internal enum RootKind
{
    /// <summary>A root of a program outside the targets: base checks only (FR-11 — Common Files/Temp exe folders ARE foreign roots).</summary>
    Foreign,

    /// <summary>A root of a removal target (InstallLocation, package data, contributor).</summary>
    Target,

    /// <summary>The folder of an exe of a removal target (DisplayIcon/UninstallString): + the Common Files/Temp assumption.</summary>
    TargetExecutableFolder,
}

/// <summary>
/// F-027 FR-7 (ADR-003 p.5): may a path be an anchor root. One object per capture/build. Uses the SAME S-03 data as the guard
/// (<see cref="ProtectedPathSet"/>, <see cref="QuarantineFolders"/>) — no second table. A required known folder that cannot be
/// determined rejects every path.
/// </summary>
internal sealed class AnchorPathPolicy
{
    private static readonly string[] StandardProgramFiles = ["Program Files", "Program Files (x86)"];

    private readonly ProtectedPathSet _protected;
    private readonly IReadOnlyList<NormalizedPath> _quarantine;
    private readonly IReadOnlyList<NormalizedPath> _commonFiles;
    private readonly IReadOnlyList<NormalizedPath> _temp;

    private AnchorPathPolicy(
        ProtectedPathSet protectedPaths,
        IReadOnlyList<NormalizedPath> quarantine,
        IReadOnlyList<NormalizedPath> commonFiles,
        IReadOnlyList<NormalizedPath> temp)
    {
        _protected = protectedPaths;
        _quarantine = quarantine;
        _commonFiles = commonFiles;
        _temp = temp;
    }

    public static AnchorPathPolicy Create(ISystemEnvironment environment, PathNormalizer normalizer, AppSettings settings, ILogger log)
    {
        var protectedPaths = ProtectedPathSet.Build(environment, normalizer);
        if (protectedPaths.MissingRequired is { } missing)
        {
            log.LogWarning("Anchors: protected location {Folder} is unknown — no path becomes an anchor root (S-03).", missing);
        }

        var quarantine = QuarantineFolders.Build(settings, normalizer).Folders;
        return new AnchorPathPolicy(
            protectedPaths,
            quarantine,
            Known(environment, normalizer, (KnownFolder.CommonProgramFiles, null), (KnownFolder.CommonProgramFilesX86, null)),
            Known(environment, normalizer, (KnownFolder.UserTemp, null), (KnownFolder.LocalAppData, "Temp")));
    }

    /// <summary>null if the path may be a root of this kind; otherwise the reason for the diagnostic log ("S-03, …").</summary>
    public string? Check(NormalizedPath path, RootKind kind)
    {
        if (_protected.MissingRequired is { } missing)
        {
            return $"S-03, known folder {missing} is unknown";
        }

        if (path.IsVolumeRoot)
        {
            return "S-03, volume root";
        }

        if (_protected.Match(path) is { } match)
        {
            return $"S-03, {match.Reason} {match.Subject}";
        }

        foreach (var folder in _quarantine)
        {
            if (path.IsSameOrDescendantOf(folder) || path.IsAncestorOf(folder))
            {
                return $"S-03, quarantine folder {folder.Value}";
            }
        }

        if (kind == RootKind.TargetExecutableFolder)
        {
            if (IsInCommonFiles(path))
            {
                return "FR-7, executable folder inside Common Files (shared installer engines)";
            }

            if (_temp.FirstOrDefault(path.IsSameOrDescendantOf) is { } temp)
            {
                return $"FR-7, executable folder inside Temp {temp.Value}";
            }
        }

        return null;
    }

    private bool IsInCommonFiles(NormalizedPath path)
    {
        if (_commonFiles.Any(path.IsSameOrDescendantOf))
        {
            return true;
        }

        var segments = path.Segments;
        return segments.Count >= 2
            && StandardProgramFiles.Any(p => segments[0].Equals(p, StringComparison.OrdinalIgnoreCase))
            && segments[1].Equals("Common Files", StringComparison.OrdinalIgnoreCase);
    }

    private static List<NormalizedPath> Known(ISystemEnvironment environment, PathNormalizer normalizer, params (KnownFolder Folder, string? Relative)[] rows)
    {
        var result = new List<NormalizedPath>();
        foreach (var (folder, relative) in rows)
        {
            if (environment.GetKnownFolder(folder) is not { } actual)
            {
                continue;
            }

            var path = relative is null ? actual : $@"{actual.TrimEnd('\\')}\{relative}";
            if (normalizer.Normalize(path, PathInputKind.Literal).Value is { } normalized && !result.Contains(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }
}
