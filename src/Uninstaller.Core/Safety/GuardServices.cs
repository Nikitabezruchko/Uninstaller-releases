using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Safety;

/// <summary>Dependencies shared by the built-in rules of one guard. Holds no per-target state.</summary>
internal sealed class GuardServices(
    PathNormalizer normalizer,
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    IRegistry registry,
    ISettingsStore settings,
    ILogger logger)
{
    private AppSettings? _lastWarnedSnapshot;

    public PathNormalizer Normalizer { get; } = normalizer;

    public ISystemEnvironment Environment { get; } = environment;

    public IFileSystem FileSystem { get; } = fileSystem;

    public IRegistry Registry { get; } = registry;

    public ISettingsStore Settings { get; } = settings;

    public ILogger Logger { get; } = logger;

    /// <summary>Fresh in Recheck, scan-scoped in Evaluate.</summary>
    public ProtectedPathSet ProtectedPaths(SafetyCheck check) =>
        check.IsRecheck ? BuildProtectedPaths() : check.Context.Cache.GetProtectedPaths(BuildProtectedPaths);

    public ProtectedPathSet BuildProtectedPaths() => ProtectedPathSet.Build(Environment, Normalizer);

    /// <summary>Fresh in Recheck; in Evaluate cached by the reference of the snapshot.</summary>
    public QuarantineFolders QuarantineFolders(SafetyCheck check, AppSettings snapshot) =>
        check.IsRecheck ? BuildQuarantineFolders(snapshot) : check.Context.Cache.GetQuarantineFolders(snapshot, BuildQuarantineFolders);

    /// <summary>FR-10, FR-11: current + previous folders (Text input). Empty or unusable values protect nothing by themselves
    /// (the "$*" volume-root rule and the marker do) and are reported once per snapshot.</summary>
    public QuarantineFolders BuildQuarantineFolders(AppSettings snapshot)
    {
        var result = Safety.QuarantineFolders.Build(snapshot, Normalizer);
        var unusable = result.Unusable;
        if (unusable.Count > 0 && !ReferenceEquals(Interlocked.Exchange(ref _lastWarnedSnapshot, snapshot), snapshot))
        {
            Logger.LogWarning(
                "Safety: {Count} quarantine folder value(s) in the settings cannot be normalized and protect nothing by themselves: {Values}",
                unusable.Count,
                string.Join(" | ", unusable.Select(v => $"'{v}'")));
        }

        return result;
    }

    /// <summary>Directory listing: fresh in Recheck, scan-scoped in Evaluate (keyed ordinal). Recheck reuses it only between the
    /// elements of one subfolder which goes whole (S-14, P-108, <see cref="SafetyContext.ForSubtree"/>).</summary>
    public DirectoryListing Listing(SafetyCheck check, string directory, string childName)
    {
        if (!check.IsRecheck)
        {
            return check.Context.Cache.GetListing(directory, d => DirectoryListing.Load(FileSystem, d));
        }

        if (check.Context is not { Listings: { } listings, IsRestore: false })
        {
            return DirectoryListing.Load(FileSystem, directory, childName, check.Context.IsRestore);
        }

        if (!listings.TryGetValue(directory, out var listing))
        {
            // The whole list, not one name of it: the next element asks for another child of the same folder.
            listings[directory] = listing = DirectoryListing.Load(FileSystem, directory);
        }

        return listing;
    }
}
