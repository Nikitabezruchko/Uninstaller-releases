using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning.Contents;

namespace Uninstaller.Core.Scanning;

/// <summary>Everything the S-10 walk needs from the scan.</summary>
/// <param name="Containers">Targets allowed only by <see cref="ISafetyGuard.EvaluateContainer"/> (F-082 FR-8): never "whole".</param>
internal sealed record ConsolidationInput(
    ISafetyGuard Guard,
    SafetyContext Safety,
    ForeignInstallIndex Index,
    OwnershipResolver Resolver,
    IReadOnlySet<FindingTarget> Containers,
    int MaxParallelism,
    Action<FindingTarget>? BeforeRecheck = null);

/// <summary>
/// F-082 S-10 (stage InspectingContents): for every folder / key finding — its mode (whole / element-wise / if empty), the excluded
/// elements with reasons and the size of the included ones (F-029 FR-8). Covering, not skipped findings are walked (top-level trees
/// in parallel, at most <see cref="ConsolidationInput.MaxParallelism"/>); nested findings of the same owner are planned inside the
/// walk of their parent. A folder on a volume other than a local fixed one is not walked (F-029 AC-22). Read-only: only
/// Enumerate*/Get* of the abstractions, and the guard. A failure of one finding (except cancellation) leaves it "if empty", incomplete,
/// size unknown (fail-safe).
/// </summary>
public sealed class FolderConsolidator(
    IFileSystem fileSystem,
    IRegistry registry,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    RegistryValuePathReader values,
    ILogger<FolderConsolidator> log)
{
    internal async Task<ImmutableArray<Finding>> ConsolidateAsync(ImmutableArray<Finding> top, ConsolidationInput input, CancellationToken ct)
    {
        var lookup = new FindingLookup(top);
        var results = new ConcurrentDictionary<Finding, Outcome>(ReferenceEqualityComparer.Instance);
        var files = new FileContentWalker(fileSystem, normalizer, input, lookup, results, log);
        var keys = new RegistryContentWalker(registry, normalizer, values, input, lookup, results, log);
        await Parallel.ForEachAsync(
            top,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, input.MaxParallelism), CancellationToken = ct },
            (finding, token) =>
            {
                Process(finding, input, lookup, files, keys, results, token);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var rebuilt = new List<Finding>(top.Length);
        foreach (var finding in top)
        {
            if (Rebuild(finding, results) is { } built)
            {
                rebuilt.Add(built);
            }
        }

        return [.. rebuilt];
    }

    private void Process(Finding finding, ConsolidationInput input, FindingLookup lookup, FileContentWalker files, RegistryContentWalker keys, ConcurrentDictionary<Finding, Outcome> results, CancellationToken ct)
    {
        var isContainer = finding.Target is FileSystemTarget { IsDirectory: true } or RegistryKeyTarget;
        if (isContainer && finding.SkipReason is null && !results.ContainsKey(finding))
        {
            try
            {
                if (PlanBuilder.Covers(finding))
                {
                    Walk(finding, input, lookup, files, keys, results, ct);
                }
                else
                {
                    // AC-13: the contents are not walked and inherit nothing; only the child findings are removed.
                    results[finding] = Outcome.IfEmptyFromChildren with { HasOthers = HasOthers(finding, files, keys) };
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                log.LogError(e, "Scan: contents of {Target} could not be inspected; it is not removed whole and its size is unknown.", FindingAssembler.Describe(finding.Target));
                results[finding] = Outcome.Failed;
            }
        }

        foreach (var child in finding.Children)
        {
            Process(child, input, lookup, files, keys, results, ct);
        }
    }

    /// <summary>S-06: a folder that stays because of its neighbours is not shown. Unknown (a link, another volume) = no.</summary>
    private bool HasOthers(Finding finding, FileContentWalker files, RegistryContentWalker keys)
    {
        if (finding.Target is not FileSystemTarget folder)
        {
            return keys.HasOthers(finding);
        }

        try
        {
            return environment.GetVolumeForPath(folder.Path.Value) is { Kind: VolumeKind.Fixed }
                && fileSystem.GetEntry(folder.Path.Value) is { IsReparsePoint: false }
                && files.HasOthers(finding);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Scan: {Target} cannot be read ({Kind}).", folder.Path, e.Kind);
            return false;
        }
    }

    private void Walk(Finding finding, ConsolidationInput input, FindingLookup lookup, FileContentWalker files, RegistryContentWalker keys, ConcurrentDictionary<Finding, Outcome> results, CancellationToken ct)
    {
        if (finding.Target is RegistryKeyTarget { Key: var key })
        {
            // F-030 FR-2: a link key is never entered — as a folder link below. A read error fails the finding (caller).
            if (registry.GetKeyInfo(key.Hive, RegistryView.Registry64, key.PhysicalSubKey) is { IsLink: true })
            {
                results[finding] = new Outcome(null, null);
                return;
            }

            keys.Walk(finding, ct);
            return;
        }

        var folder = (FileSystemTarget)finding.Target;
        var volume = environment.GetVolumeForPath(folder.Path.Value);
        if (volume is not { Kind: VolumeKind.Fixed })
        {
            // Design decision 5: contents of removable/network volumes are not walked; the size is unknown.
            log.LogInformation("Scan: {Target} is not on a local fixed volume ({Kind}); its contents are not inspected.", folder.Path, volume?.Kind);
            var plan = ContentPlan.Create(ContentMode.IfEmpty, [new ExcludedElement(folder, ExclusionReason.NotWalked, null, [])], [], isComplete: false);
            results[finding] = new Outcome(plan, null);
            return;
        }

        var entry = fileSystem.GetEntry(folder.Path.Value);
        if (entry is null)
        {
            log.LogInformation("Scan: {Target} vanished before its contents were inspected; the finding is dropped.", folder.Path);
            results[finding] = Outcome.Vanished;
            return;
        }

        if (entry.IsReparsePoint)
        {
            // S-13, F-029 AC-9: the link itself is the finding — 0 bytes, never entered, not a container.
            results[finding] = new Outcome(null, 0);
            return;
        }

        // BUG-049-03: a folder of %TEMP% goes whole unless something real is inside; otherwise it is planned like any other.
        var inside = !input.Containers.Contains(finding.Target) && TempFolder.Applies(finding, environment, normalizer)
            ? lookup.Below(folder.Path).ToList() : null;
        if (inside is null || inside.Any(f => !ReferenceEquals(f.Owner, finding.Owner) || f.SkipReason is not null
            || f.Group == FindingGroup.Saves || f.Evidence.Any(e => e.Data.ContainsKey(EvidenceDataKeys.SharedFolder))))
        {
            files.Walk(finding, ct);
            return;
        }

        var check = TempFolder.Check(folder.Path, finding.Owner, input.Index, input.Guard, input.Safety, isRecheck: false, normalizer,
            registry, fileSystem, fileSystem.EnumerateDirectory, log, ct);
        if (!check.IsClean)
        {
            files.Walk(finding, ct, check.Kept);
            return;
        }

        results[finding] = new Outcome(ContentPlan.Create(ContentMode.Whole, [], [], isComplete: true).AsTakingEverything(), check.Size);
        foreach (var file in inside.Where(f => f.Target is FileSystemTarget { IsDirectory: false }))
        {
            results[file] = new Outcome(null, fileSystem.GetEntry(((FileSystemTarget)file.Target).Path.Value)?.Length);
        }
    }

    private static ContentPlan? PlanOf(Finding finding, Outcome outcome, List<Finding> children) =>
        outcome.Plan is { Mode: ContentMode.IfEmpty } plan && !PlanBuilder.Covers(finding)
        && (outcome.HasOthers || children.Any(c => c.Contents is { } inner && (inner.KeepsOthers || !inner.Excluded.IsEmpty)))
            ? plan.WithOthers()
            : outcome.Plan;

    /// <summary>Bottom-up: children first (an "if empty" size is the sum of its children), vanished findings dropped.</summary>
    private static Finding? Rebuild(Finding finding, ConcurrentDictionary<Finding, Outcome> results)
    {
        results.TryGetValue(finding, out var outcome);
        if (outcome?.Removed == true)
        {
            return null;
        }

        var children = new List<Finding>(finding.Children.Count);
        foreach (var child in finding.Children)
        {
            if (Rebuild(child, results) is { } built)
            {
                children.Add(built);
            }
        }

        var result = children.Count == finding.Children.Count && children.Zip(finding.Children).All(p => ReferenceEquals(p.First, p.Second))
            ? finding
            : finding.WithChildren(children);
        if (outcome is null)
        {
            return result;
        }

        var size = outcome.SizeFromChildren
            ? children.Any(c => c.SizeBytes is null) ? null : children.Sum(c => c.SizeBytes!.Value)
            : outcome.Size;
        result = result.WithSize(size);
        return result.Target is FileSystemTarget { IsDirectory: true } or RegistryKeyTarget ? result.WithContents(PlanOf(finding, outcome, children)) : result;
    }
}
