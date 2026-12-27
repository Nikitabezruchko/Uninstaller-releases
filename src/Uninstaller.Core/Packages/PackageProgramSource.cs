using Microsoft.Extensions.Logging;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Packages;

/// <summary>
/// F-091: the packages of one manager as programs. Never merged with other records. While the manager is installed, a hidden holder record
/// keeps its folders foreign (S-05), also when the list of packages cannot be read. Read-only.
/// </summary>
public sealed class PackageProgramSource(IPackageTool tool, ILogger<PackageProgramSource> log) : IProgramSource
{
    // After the registry and the launchers.
    private const int Priority = 20;

    private IReadOnlyList<ProgramRecord> _lastGood = [];

    public string Id => tool.Id;

    public Task<SourceReadResult> ReadAsync(CancellationToken ct) => Task.Run(
        () =>
        {
            try
            {
                List<ProgramRecord> records = tool.IsInstalled() ? [Holder(), .. tool.ReadPackages(ct).Select(Record)] : [];
                _lastGood = records;
                return new SourceReadResult(records, new SourceStatus(SourceState.Loaded, null));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "The packages of {Tool} cannot be read; its folders stay protected.", tool.Id);
                return new SourceReadResult([Holder(), .. _lastGood.Where(r => r.Data.LauncherRole != LauncherRole.RootsHolder)],
                    new SourceStatus(SourceState.Failed, e.Message));
            }
        },
        ct);

    private ProgramRecord Holder() => new(ProgramIds.LauncherRoots(tool.Id), tool.Id, null, Priority,
        new ProgramData { LauncherId = tool.Id, LauncherRole = LauncherRole.RootsHolder }, []);

    private ProgramRecord Record(InstalledPackage package) => new(ProgramIds.Package(tool.Id, package.Id), tool.Id, null, Priority,
        new ProgramData
        {
            DisplayName = package.DisplayName,
            Version = package.Version,
            InstallLocation = package.Folder is { } folder ? new RegText(folder, false) : null,
            UrlInfoAbout = package.HomePage,
            InstallerType = tool.InstallerType,
        }, []);
}

/// <summary>F-091, S-05: the folders of the package managers are foreign roots of their holder records.</summary>
public sealed class PackageAnchorContributor(IEnumerable<IPackageTool> tools) : IAnchorContributor
{
    private readonly IPackageTool[] _tools = [.. tools];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> _known = new();

    public string Id => "packages";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot) => TargetContribution.None;

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return
        [
            .. from tool in _tools
               let holder = ProgramIds.LauncherRoots(tool.Id)
               where snapshot.Find(holder) is not null
               from root in RootsOf(tool)
               select new ForeignRootContribution(holder, root),
        ];
    }

    /// <summary>One unreadable manager must not take the protection from the other one; without roots seen before it is an error (fail-closed).</summary>
    private IReadOnlyList<string> RootsOf(IPackageTool tool)
    {
        try
        {
            return _known[tool.Id] = tool.ProtectedRoots();
        }
        catch (Abstractions.SystemIoException) when (_known.TryGetValue(tool.Id, out var known))
        {
            return known;
        }
    }
}
