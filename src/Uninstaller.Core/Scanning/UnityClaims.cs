using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// P-100: the folders of <c>LocalLow</c> that programs which STAY declare as their own (<see cref="UnityAppInfo"/>). One check of a
/// candidate PATH, whatever branch or evidence proposed it, shared by the search and the re-checks before a removal (S-14). Read once, at
/// the first path under <c>LocalLow</c>. Not thread-safe: one instance per scan or run. Read-only.
/// </summary>
internal sealed class UnityClaims(
    ForeignInstallIndex index,
    IEnumerable<RemovalTarget> stayingTargets,
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger log,
    CancellationToken ct)
{
    private readonly NormalizedPath? _low = environment.GetKnownFolder(KnownFolder.LocalAppDataLow) is { } raw
        ? normalizer.Normalize(raw, PathInputKind.Literal).Value : null;

    private List<NormalizedPath>? _folders;
    private bool _unknown;

    /// <summary>The path is a declared folder, lies in one or holds one.</summary>
    public bool Claims(NormalizedPath path) =>
        IsInLocalLow(path) && Folders().Any(f => path.Equals(f) || path.IsDescendantOf(f) || f.IsDescendantOf(path));

    /// <summary>A path of <c>LocalLow</c> while some declaration of a program that stays cannot be read: it may be anybody's.</summary>
    public bool IsUnknown(NormalizedPath path)
    {
        if (!IsInLocalLow(path))
        {
            return false;
        }

        Folders(); // reads the declarations once
        return _unknown;
    }

    /// <summary>The candidates of one provider: claimed folders are dropped. When a declaration of a program that stays cannot be
    /// read, whose folder is whose is unknown and the rest of <c>LocalLow</c> is Low (not ticked).</summary>
    public IReadOnlyList<Candidate> Apply(IReadOnlyList<Candidate> candidates)
    {
        var result = new List<Candidate>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (candidate.Target is not FileSystemTarget file || !IsInLocalLow(file.Path))
            {
                result.Add(candidate);
            }
            else if (Claims(file.Path))
            {
                log.LogInformation("Leftovers: '{Path}' is declared by a program that stays (app.info); not proposed.", file.Path);
            }
            else
            {
                result.Add(_unknown ? Doubtful(candidate) : candidate);
            }
        }

        return result;
    }

    private bool IsInLocalLow(NormalizedPath path) => _low is not null && path.IsDescendantOf(_low);

    private static Candidate Doubtful(Candidate candidate) => new(candidate.Target, candidate.Group,
        candidate.Evidence.Select(e => new Evidence(e.Kind, Confidence.Low, e.Program, e.Source, e.Data, e.CoversContents)),
        candidate.ReferencedPaths, candidate.SizeBytes, candidate.Skip);

    private List<NormalizedPath> Folders()
    {
        if (_folders is not null)
        {
            return _folders;
        }

        var folders = new List<NormalizedPath>();
        var roots = index.Foreign.SelectMany(p => p.Roots)
            .Concat(stayingTargets.SelectMany(t => index.GetTargetRoots(t).Select(r => r.Root.Path)))
            .Distinct();
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            var declarations = UnityAppInfo.ReadRoot(fileSystem, root.Value, log, claim: true, out var unreadable);
            _unknown |= unreadable;
            foreach (var declaration in declarations)
            {
                var raw = $@"{_low!.Value}\{declaration.Company}\{declaration.Product}";
                if (normalizer.Normalize(raw, PathInputKind.Literal) is { IsSuccess: true } path)
                {
                    folders.Add(path.Value);
                }
            }
        }

        return _folders = folders;
    }
}
