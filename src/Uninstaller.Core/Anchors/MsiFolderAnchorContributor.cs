using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// BUG-027-01: most MSI programs record neither InstallLocation nor an exe icon, so nothing said where they live: their processes were not
/// offered for closing and what they left was not found. BEFORE the uninstall the folder is taken from the component list of Windows
/// Installer. A root only when a file of this product alone lies in a folder named exactly after the program, outside data and personal
/// folders, and no other product keeps anything in it; outside the standard places for programs an own exe must lie right in it. Any doubt — nothing. Read-only, synchronous.
/// </summary>
public sealed class MsiFolderAnchorContributor(
    IRegistry registry,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    IFileSystem fileSystem,
    TimeProvider time,
    ILogger<MsiFolderAnchorContributor> log) : IAnchorContributor
{
    /// <summary>A snapshot stays the same while the list of programs does; a product without a record may appear meanwhile.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);
    private readonly Lock _gate = new();

    // One list per catalog snapshot: the programs of a batch are captured from the same one. Never kept for a newer snapshot.
    private WeakReference<CatalogSnapshot>? _snapshot;
    private long _readAt;
    private IReadOnlyList<MsiComponentPath> _components = [];

    internal const string ContributorId = "msi-folder";

    public string Id => ContributorId;

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var data = program.Registrations.IsDefault ? [program.Data] : program.Registrations.Add(program.Data);
        var codes = data.Select(d => d.ProductCode).Where(c => Guid.TryParseExact(c, "B", out _)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (codes.Count == 0 || data.Any(d => !string.IsNullOrWhiteSpace(d.InstallLocation?.Value)) || HasOwnIcon(data))
        {
            return TargetContribution.None; // a folder is already known: the usual anchors decide
        }

        IReadOnlyList<MsiComponentPath> components;
        try
        {
            components = Components(snapshot);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "MSI folder: the component list cannot be read ({Kind}); no folder for {Program}.", e.Kind, program.Id);
            return TargetContribution.None;
        }

        var others = snapshot.Programs.Where(p => p.Id != program.Id).Select(p => p.Data.Publisher);
        var name = NameProfile.Create(program.Data.DisplayName, program.Data.Publisher, others);
        var places = Places();
        var folders = components
            .Where(c => !c.IsShared && !c.Path.EndsWith('\\') && codes.Contains(c.ProductCode))
            .Select(c => FolderOf(c.Path, name, places))
            .OfType<NormalizedPath>()
            .Distinct()
            .ToList();
        var foreign = folders.Count == 0 ? [] : components.Where(c => !codes.Contains(c.ProductCode)).ToList();
        var roots = new List<string>();
        foreach (var folder in folders)
        {
            if (foreign.FirstOrDefault(c => LiesIn(c.Path, folder)) is { Path: { } path } other)
            {
                log.LogInformation("MSI folder: {Folder} of {Program} also holds {Path} of product {Product}; not a root.",
                    folder, program.Id, path, other.ProductCode);
                continue;
            }

            roots.Add(folder.Value);
        }

        return roots.Count == 0 ? TargetContribution.None : new TargetContribution([], roots);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];

    private IReadOnlyList<MsiComponentPath> Components(CatalogSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_snapshot is null || !_snapshot.TryGetTarget(out var known) || !ReferenceEquals(known, snapshot)
                || time.GetElapsedTime(_readAt) >= MaxAge)
            {
                _snapshot = null;
                _readAt = time.GetTimestamp();
                _components = MsiComponentPaths.Read(registry);
                _snapshot = new WeakReference<CatalogSnapshot>(snapshot);
            }

            return _components;
        }
    }

    /// <summary>In the standard places for programs — the topmost folder of the file named exactly after the program. Elsewhere such a folder
    /// may be the user's own ("D:\Blender" with projects and the program in "D:\Blender\4.2"): only the folder of an own exe counts.</summary>
    private NormalizedPath? FolderOf(string file, NameProfile name, Place[] places)
    {
        if (normalizer.Normalize(file, PathInputKind.Literal) is not { IsSuccess: true, Value: { } path })
        {
            return null;
        }

        for (var depth = 1; depth < path.Segments.Count; depth++)
        {
            var folder = path.Prefix(depth);
            if (ProgramFolderName.IsExact(name, folder))
            {
                // The deepest known place decides: "%LocalAppData%\Programs" is for programs, the rest of the profile is not.
                switch (places.Where(p => folder.IsSameOrDescendantOf(p.Path)).MaxBy(p => p.Path.Segments.Count))
                {
                    case { ForPrograms: true }:
                        return folder;
                    case null when depth == path.Segments.Count - 1 && path.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase):
                        return folder;
                }
            }
        }

        return null;
    }

    private bool LiesIn(string path, NormalizedPath folder)
    {
        if ((path.Contains('~', StringComparison.Ordinal) || path.Contains(@"\\", StringComparison.Ordinal)) && normalizer.Normalize(path.TrimEnd('\\'), PathInputKind.Literal) is { IsSuccess: true } full)
        {
            path = full.Value.Value;
        }

        return path.StartsWith(folder.Value, StringComparison.OrdinalIgnoreCase)
            && (path.Length == folder.Value.Length || path[folder.Value.Length] == '\\');
    }

    /// <summary>An exe icon outside Windows (where Windows Installer caches the icons) gives the usual anchors a folder.</summary>
    private bool HasOwnIcon(IEnumerable<ProgramData> data) =>
        data.Select(d => _roots.IconFile(d.DisplayIcon)).OfType<NormalizedPath>()
            .Any(icon => icon.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !(Known(KnownFolder.Windows) is { } windows && icon.IsDescendantOf(windows)));

    private Place[] Places()
    {
        var local = environment.GetKnownFolder(KnownFolder.LocalAppData) is { Length: > 0 } folder ? $@"{folder.TrimEnd('\\')}\Programs" : null;
        return
        [
            .. DataFolders.Select(Known).OfType<NormalizedPath>().Select(p => new Place(p, ForPrograms: false)),
            .. new[] { KnownFolder.ProgramFiles, KnownFolder.ProgramFilesX86 }.Select(Known).OfType<NormalizedPath>()
                .Select(p => new Place(p, ForPrograms: true)),
            .. local is not null && normalizer.Normalize(local, PathInputKind.Literal) is { IsSuccess: true } own
                ? [new Place(own.Value, ForPrograms: true)]
                : Array.Empty<Place>(),
        ];
    }

    /// <summary>System and data folders, and the personal ones, which the user may have moved to another drive.</summary>
    private static readonly KnownFolder[] DataFolders =
    [
        KnownFolder.Windows, KnownFolder.UserProfiles, KnownFolder.UserProfile, KnownFolder.ProgramData, KnownFolder.CommonProgramFiles,
        KnownFolder.CommonProgramFilesX86, KnownFolder.RoamingAppData, KnownFolder.LocalAppData, KnownFolder.LocalAppDataLow, KnownFolder.UserTemp,
        KnownFolder.Documents, KnownFolder.Desktop, KnownFolder.PublicDesktop, KnownFolder.Downloads, KnownFolder.PublicDocuments,
        KnownFolder.SavedGames, KnownFolder.Music, KnownFolder.Pictures, KnownFolder.Videos, KnownFolder.Favorites, KnownFolder.Templates,
        KnownFolder.OneDrive,
    ];

    private NormalizedPath? Known(KnownFolder folder) =>
        environment.GetKnownFolder(folder) is { Length: > 0 } path && normalizer.Normalize(path.TrimEnd('\\'), PathInputKind.Literal) is { IsSuccess: true } known
            ? known.Value
            : null;

    private sealed record Place(NormalizedPath Path, bool ForPrograms);
}
