using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-037: LOCAL firewall rules (both directions, all profiles, enabled or not, allow and block) whose application is the own exe of ONE
/// removal target or a file strictly inside its fully trusted root (FR-1…3). The target is the name of the rule, offered only when it is
/// the ONLY entry with that name among ALL entries (foreign, disabled, policy, unreadable); if the completeness of that check cannot be
/// proved (an entry with an unreadable name) nothing is offered. A rule for all applications, an empty or relative path, a policy or
/// unknown origin, a service or package alone, a Windows file or a link is never offered. Only PROPOSES; read-only; never changes a rule.
/// Removal is F-052 (until then the findings are view only). One unreadable rule is skipped, the rest are checked (FR-4). Stateless.
/// </summary>
public sealed class FirewallLeftoverProvider(
    IFirewall firewall,
    IFileSystem files,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    ILogger<FirewallLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "firewall";

    public string Id => "firewall";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Firewall];

    public async Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (firewall): no foreign-install index; nothing is proposed.");
            return [];
        }

        // A failure of the pass itself is the failure of the source: F-028 FR-11…12 reports it as "not checked".
        var reads = await firewall.GetRulesAsync(ct).ConfigureAwait(false);
        var windows = environment.GetKnownFolder(KnownFolder.Windows) is { } folder ? normalizer.Normalize(folder, PathInputKind.Literal).Value : null;
        if (windows is null)
        {
            log.LogInformation("Leftovers (firewall): the Windows folder is unknown; nothing is proposed (S-03).");
            return [];
        }

        if (!FirewallLocations.AllNamesKnown(reads))
        {
            log.LogInformation("Leftovers (firewall): a rule with an unreadable name exists; uniqueness cannot be proved, nothing is proposed (FR-2).");
            return [];
        }

        var counts = FirewallLocations.NameCounts(reads);
        var result = new List<Candidate>();
        foreach (var read in reads)
        {
            ct.ThrowIfCancellationRequested();
            if (read.Definition is null)
            {
                log.LogInformation("Leftovers (firewall): a rule cannot be read ({Kind}); skipped.", read.Error);
            }
            else if (counts[read.Name!.Trim()] == 1)
            {
                Scan(context, index, read.Definition, windows, result);
            }
        }

        return result;
    }

    private void Scan(ScanContext context, ForeignInstallIndex index, FirewallRuleDefinition rule, NormalizedPath windows, List<Candidate> result)
    {
        // FR-1: only a local rule with an explicit path to ONE exe; FR-3: not a Windows file.
        if (!FirewallLocations.IsAddressable(rule) || FirewallLocations.ExeOf(rule.ApplicationName, normalizer) is not { } exe
            || exe.IsSameOrDescendantOf(windows))
        {
            return;
        }

        // R1-3 of P-34: the file system is asked only for a rule that is already bound in memory.
        var bound = context.ScannedTargets.Where(t => ShortcutBinding.Binds(index, t, exe)).ToList();
        if (bound.Count == 0 || !ScanChecks.LinkFree(files, exe, log, Area) || !ScanChecks.TargetUsable(files, exe, log, Area))
        {
            return;
        }

        foreach (var target in bound)
        {
            ImmutableArray<NormalizedPath> references = [exe]; // S-06 / F-082
            result.Add(new Candidate(new FirewallRuleTarget(rule.Name), FindingGroup.Firewall, [ProofOf(index, target, rule, exe)], references));
        }
    }

    private static Evidence ProofOf(ForeignInstallIndex index, RemovalTarget target, FirewallRuleDefinition rule, NormalizedPath exe)
    {
        var data = new List<KeyValuePair<string, string>>();
        if (index.GetTargetExecutables(target).Contains(exe))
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
        data.Add(new(EvidenceDataKeys.FirewallApplication, rule.ApplicationName!));
        data.Add(new(EvidenceDataKeys.FirewallDirection, FirewallLocations.DirectionText(rule.Direction)));
        data.Add(new(EvidenceDataKeys.FirewallAction, FirewallLocations.ActionText(rule.Allow)));
        data.Add(new(EvidenceDataKeys.FirewallProfiles, FirewallLocations.ProfilesText(rule.Profiles)));
        data.Add(new(EvidenceDataKeys.FirewallEnabled, FirewallLocations.EnabledText(rule.Enabled)));
        return new Evidence(EvidenceKind.FirewallApplication, Confidence.High, target.Program, $"firewall:{rule.Name}", data);
    }
}
