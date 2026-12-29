using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning.Providers;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// P-100, P-104: what programs which STAY declare as their own (<see cref="UnityAppInfo"/>) - the saves folder
/// <c>LocalLow\Company\Product</c> and the settings key <c>HKCU\Software\Company\Product</c>. One check of a candidate, whatever
/// branch or evidence proposed it, shared by the search and the re-checks before a removal (S-14). The declarations are read once, at
/// the first object that could be claimed. Not thread-safe: one instance per scan or run. Read-only.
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

    private List<UnityDeclaration>? _declared;
    private List<NormalizedPath>? _folders;
    private bool _unknown;

    /// <summary>The object is what a declaration names, lies in it or (a folder or a key) holds it.</summary>
    public bool Claims(FindingTarget target) => target switch
    {
        FileSystemTarget file => IsInLocalLow(file.Path)
            && Folders().Any(f => file.Path.Equals(f) || file.Path.IsDescendantOf(f) || f.IsDescendantOf(file.Path)),
        // A company key holds the product; a value is claimed only inside the product key.
        RegistryKeyTarget key => IsSettings(key.Key, depth: 2) && IsDeclared(key.Key),
        RegistryValueTarget value => IsSettings(value.Key, depth: 3) && IsDeclared(value.Key),
        _ => false,
    };

    /// <summary>A saves folder or a settings key while some declaration of a program that stays cannot be read: it may be anybody's.</summary>
    public bool IsUnknown(FindingTarget target)
    {
        var possible = target switch
        {
            FileSystemTarget file => IsInLocalLow(file.Path),
            RegistryKeyTarget key => IsSettings(key.Key, depth: 2),
            RegistryValueTarget value => IsSettings(value.Key, depth: 3),
            _ => false,
        };
        if (!possible)
        {
            return false;
        }

        Declarations(); // reads them once
        return _unknown;
    }

    /// <summary>The candidates of one provider: claimed objects are dropped. When a declaration of a program that stays cannot be
    /// read, whose folder or key is whose is unknown and the rest of them is Low (not ticked).</summary>
    public IReadOnlyList<Candidate> Apply(IReadOnlyList<Candidate> candidates)
    {
        var result = new List<Candidate>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (Claims(candidate.Target))
            {
                log.LogInformation("Leftovers: {Target} is declared by a program that stays (app.info); not proposed.", candidate.Target);
            }
            else
            {
                result.Add(IsUnknown(candidate.Target) ? Doubtful(candidate) : candidate);
            }
        }

        return result;
    }

    private bool IsInLocalLow(NormalizedPath path) => _low is not null && path.IsDescendantOf(_low);

    /// <summary><c>HKCU\Software\...</c>, where Unity keeps PlayerPrefs. Windows' own branches are nobody's claim: an untrusted
    /// <c>app.info</c> naming "Microsoft" must not protect Run values or Uninstall keys.</summary>
    private static bool IsSettings(RegistryPath key, int depth) => key.Hive == RegistryHive.CurrentUser && key.Segments.Count >= depth
        && key.Segments[0].Equals("Software", StringComparison.OrdinalIgnoreCase)
        && !RegistryLeftoverProvider.NeverListed.Contains(key.Segments[1]);

    private bool IsDeclared(RegistryPath key) => Declarations().Any(d => Same(key.Segments[1], d.Company)
        && (key.Segments.Count == 2 || Same(key.Segments[2], d.Product)));

    /// <summary>Compared the way the name would land on the disk, as the declaration was read: the registry keeps characters and
    /// trailing dots which a folder name cannot.</summary>
    private static bool Same(string segment, string declared) =>
        UnityAppInfo.AsOnDisk(segment).Equals(declared, StringComparison.OrdinalIgnoreCase);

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
        foreach (var declaration in Declarations())
        {
            var raw = $@"{_low!.Value}\{declaration.Company}\{declaration.Product}";
            if (normalizer.Normalize(raw, PathInputKind.Literal) is { IsSuccess: true } path)
            {
                folders.Add(path.Value);
            }
        }

        return _folders = folders;
    }

    private List<UnityDeclaration> Declarations()
    {
        if (_declared is not null)
        {
            return _declared;
        }

        var declared = new List<UnityDeclaration>();
        var roots = index.Foreign.SelectMany(p => p.Roots)
            .Concat(stayingTargets.SelectMany(t => index.GetTargetRoots(t).Select(r => r.Root.Path)))
            .Distinct();
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            declared.AddRange(UnityAppInfo.ReadRoot(fileSystem, root.Value, log, claim: true, out var unreadable));
            _unknown |= unreadable;
        }

        return _declared = declared;
    }
}
