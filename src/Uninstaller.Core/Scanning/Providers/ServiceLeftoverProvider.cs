using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-032: registered services (also stopped and disabled) that run, in their OWN process, the program's own exe or a file strictly inside
/// its fully trusted root (FR-1…3). The target is the system name of the service; the display name and the state prove nothing. Drivers,
/// shared-host services, Windows files, ambiguous commands and links are never proposed. The command is parsed, never run. The finding
/// is selected by S-11 like any other (removal is F-050, see <see cref="DefaultSelection"/>). One unreadable service is skipped, the rest are checked (FR-4).
/// Only PROPOSES; read-only. Stateless.
/// </summary>
public sealed class ServiceLeftoverProvider(
    IServiceManager services,
    IFileSystem files,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    ILogger<ServiceLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "services";

    public string Id => "services";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Services];

    public async Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (services): no foreign-install index; nothing is proposed.");
            return [];
        }

        // A failure of the list itself is the failure of the source: F-028 FR-11…12 reports it as "not checked".
        var listing = await services.GetServicesAsync(ct).ConfigureAwait(false);
        var windows = environment.GetKnownFolder(KnownFolder.Windows) is { } folder ? normalizer.Normalize(folder, PathInputKind.Literal).Value : null;
        if (windows is null)
        {
            log.LogInformation("Leftovers (services): the Windows folder is unknown; nothing is proposed (S-03).");
            return [];
        }

        // FR-1: drivers and shared-host services are out. R1-4: ONE pass (one handle of the manager) for all the rest; one unreadable
        // service does not fail the others (FR-4).
        var names = listing.Where(e => e.Kind == ServiceKind.OwnProcess && !string.IsNullOrWhiteSpace(e.Name)).Select(e => e.Name).ToList();
        var reads = await services.GetConfigurationsAsync(names, ct).ConfigureAwait(false);
        var result = new List<Candidate>();
        foreach (var read in reads)
        {
            ct.ThrowIfCancellationRequested();
            if (read.Error is { } error)
            {
                log.LogInformation("Leftovers (services): service '{Name}' cannot be read ({Kind}); skipped.", read.Name, error);
            }
            else if (read.Configuration is { Kind: ServiceKind.OwnProcess } own)
            {
                Scan(context, index, own, windows, result);
            }
        }

        return result;
    }

    private void Scan(ScanContext context, ForeignInstallIndex index, ServiceConfiguration service, NormalizedPath windows, List<Candidate> result)
    {
        if (ServiceLocations.ExeOf(service.BinaryPath, normalizer) is not { } exe)
        {
            return; // FR-2: not parsable or ambiguous
        }

        if (exe.IsSameOrDescendantOf(windows))
        {
            return; // S-03: a Windows file is never ours
        }

        var bound = context.ScannedTargets.Where(t => ShortcutBinding.Binds(index, t, exe)).ToList();
        if (bound.Count == 0 || !ScanChecks.LinkFree(files, exe, log, Area) || !ScanChecks.TargetUsable(files, exe, log, Area))
        {
            return;
        }

        foreach (var target in bound)
        {
            var own = index.GetTargetExecutables(target).Contains(exe);
            var data = new List<KeyValuePair<string, string>>();
            if (own)
            {
                data.Add(new(EvidenceDataKeys.Exe, exe.Value));
            }
            else
            {
                var root = index.GetTargetRoots(target).First(r => r.Trust == RootTrust.Full && exe.IsDescendantOf(r.Root.Path)).Root.Path;
                data.Add(new(EvidenceDataKeys.Root, root.Value));
                data.Add(new(EvidenceDataKeys.ReferencedPaths, exe.Value));
            }

            data.Add(new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand));
            data.Add(new(EvidenceDataKeys.ServiceCommand, service.BinaryPath!));
            var evidence = new Evidence(EvidenceKind.ServiceExecutable, Confidence.High, target.Program, $"service:{service.Name}", data);
            result.Add(new Candidate(new ServiceTarget(service.Name), FindingGroup.Services, [evidence],
                [exe, .. ServiceLocations.ArgumentPathsOf(service.BinaryPath, normalizer)])); // S-06: arguments too
        }
    }
}
