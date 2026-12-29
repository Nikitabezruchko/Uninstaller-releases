using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>An allowed candidate: its normalized target (the guard's verdict) and the provider.</summary>
/// <summary>An allowed candidate: its normalized target (the guard's verdict) and the provider. <see cref="IsContainer"/> — allowed
/// only by <see cref="Safety.ISafetyGuard.EvaluateContainer"/> (F-082 FR-8): never removed as a whole.</summary>
internal readonly record struct AllowedCandidate(Candidate Candidate, FindingTarget Target, string ProviderId, bool IsContainer = false);

/// <summary>
/// F-028 step "building the result", pure: merge (FR-7) → attribution (FR-9 + P-04 safety O-1) → S-06 (F-082, <see cref="OwnershipResolver"/>)
/// → Finding (S-11 inside the model) → inheritance of the skip → nesting (FR-8, F-082 FR-5) → order (FR-15). Deterministic for the same
/// input order (provider registration order, position).
/// </summary>
internal static class FindingAssembler
{
    public static ImmutableArray<Finding> Assemble(
        IReadOnlyList<AllowedCandidate> allowed,
        RemovalTargets targets,
        ForeignInstallIndex index,
        OwnershipResolver resolver,
        IReadOnlyCollection<RemovalTarget> excluded,
        ILogger log)
    {
        var findings = new List<Finding>();
        foreach (var merged in Merge(allowed))
        {
            var owner = Attribute(merged, targets, index);
            if (excluded.Contains(owner))
            {
                log.LogInformation("Scan: {Target} belongs to {Owner}, excluded from the search by S-15; dropped.", Describe(merged.Target), owner);
                continue;
            }

            try
            {
                var conflicts = resolver.FindConflicts(merged.Target, merged.Confidence, merged.ReferencedPaths, merged.Evidence);
                if (conflicts.IsEmpty && IsSharedPublisherContainer(merged))
                {
                    // Design decision 2: a "common because shared" publisher folder/key exists only to be shown as skipped.
                    log.LogInformation("Scan: publisher container {Target} conflicts with no program; dropped.", Describe(merged.Target));
                    continue;
                }

                var skip = conflicts.IsEmpty
                    ? merged.Skip
                    : SkipReason.PossiblyOwnedBy(conflicts);
                if (!conflicts.IsEmpty)
                {
                    log.LogInformation(
                        "Scan: {Target} possibly belongs to {Programs} (S-06); skipped.",
                        Describe(merged.Target),
                        string.Join(",", conflicts.Select(c => c.Id.Value)));
                }

                findings.Add(Finding.Create(merged, owner, targets, merged.SizeBytes, skip));
            }
            catch (ArgumentException e)
            {
                log.LogError(e, "Scan: a finding for {Target} violates the model and is dropped.", Describe(merged.Target));
            }
        }

        InheritSkips(findings, OwnFoldersAfterRefusal(findings, targets, index), log);
        return Nest(findings, targets);
    }

    /// <summary>Only "common publisher" evidence that does not cover the contents.</summary>
    private static bool IsSharedPublisherContainer(Candidate candidate) =>
        candidate.Evidence.All(e => e.Kind == EvidenceKind.CommonPublisherName && !e.CoversContents);

    /// <summary>S-10 (BUG-029-02): a shared folder / key found by a part of the name does not cover, but a neighbour owning it owns the inside too.</summary>
    private static bool IsPartialNameOfSharedFolder(Evidence e) => e.Kind == EvidenceKind.NameToken && e.Data.ContainsKey(EvidenceDataKeys.SharedFolder);

    /// <summary>F-082 AC-1, P-04 safety O-2: a finding below a skipped finding whose evidence covers the contents (any owner) is skipped
    /// with the same programs. A skipped publisher container (no covering evidence) does not infect its descendants (AC-2).</summary>
    /// <param name="own">F-057 FR-14: inside these folders a skip of a folder above them which rests on a word alone is not
    /// inherited.</param>
    private static void InheritSkips(List<Finding> findings, List<NormalizedPath> own, ILogger log)
    {
        var folders = new Dictionary<NormalizedPath, Finding>();
        var keys = new Dictionary<RegistryPath, Finding>();
        foreach (var finding in findings)
        {
            if (finding.SkipReason is null || !finding.Evidence.Any(e => e.CoversContents || IsPartialNameOfSharedFolder(e)))
            {
                continue;
            }

            switch (finding.Target)
            {
                case FileSystemTarget { IsDirectory: true } folder:
                    folders.TryAdd(folder.Path, finding);
                    break;
                case RegistryKeyTarget key:
                    keys.TryAdd(key.Key, finding);
                    break;
            }
        }

        if (folders.Count == 0 && keys.Count == 0)
        {
            return;
        }

        for (var i = 0; i < findings.Count; i++)
        {
            var finding = findings[i];
            if (finding.SkipReason is not null)
            {
                continue;
            }

            Finding? ancestor = null;
            switch (finding.Target)
            {
                case FileSystemTarget file:
                    for (var p = file.Path.Parent; p is not null && ancestor is null; p = p.Parent)
                    {
                        if (folders.GetValueOrDefault(p) is { } above
                            && !(IsByWordOnly(above) && own.Any(r => r.IsDescendantOf(p) && file.Path.IsSameOrDescendantOf(r))))
                        {
                            ancestor = above;
                        }
                    }

                    break;
                case RegistryKeyTarget key:
                    for (var k = key.Key.Parent; k is not null && ancestor is null; k = k.Parent)
                    {
                        ancestor = keys.GetValueOrDefault(k);
                    }

                    break;
                case RegistryValueTarget value:
                    for (var k = value.Key; k is not null && ancestor is null; k = k.Parent)
                    {
                        ancestor = keys.GetValueOrDefault(k);
                    }

                    break;
            }

            if (ancestor?.SkipReason is { } reason)
            {
                log.LogInformation("Scan: {Target} lies in the skipped {Ancestor} (S-06); skipped too.", Describe(finding.Target), Describe(ancestor.Target));
                // F-070: a skip decided by a provider has no programs (PossiblyOwnedBy would throw): it is inherited as it is.
                findings[i] = finding.WithSkipReason(reason.Kind == SkipReasonKind.PossiblyOwnedByOtherProgram ? SkipReason.PossiblyOwnedBy(reason.Programs) : reason);
            }
        }
    }

    /// <summary>F-057 FR-14: with a refused or missing (FR-17) uninstaller, the InstallLocation folder of the program confirmed by FR-12 which the search
    /// proved (High, full trust, nothing foreign at or inside, no conflict of its own). Empty in every other search.</summary>
    private static List<NormalizedPath> OwnFoldersAfterRefusal(List<Finding> findings, RemovalTargets targets, ForeignInstallIndex index)
    {
        var primary = targets.Primary;
        if (!primary.Anchors.IsUninstallerUnusable)
        {
            return [];
        }

        var trusted = index.GetTargetRoots(primary).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToHashSet();
        var installed = primary.Anchors.OwnRoots.Where(r => r.Source == AnchorRootSource.InstallLocation).Select(r => r.Path).ToHashSet();
        return [.. findings
            .Where(f => ReferenceEquals(f.Owner, primary) && f is { SkipReason: null, Confidence: Confidence.High, Target: FileSystemTarget { IsDirectory: true } })
            .Select(f => ((FileSystemTarget)f.Target).Path)
            .Where(p => trusted.Contains(p) && installed.Contains(p) && AnchorService.IsChromiumFolder(primary.Anchors, p)
                && !index.GetProgramsWithRootsBelow(p).Concat(index.GetOwners(p).Programs).Any(o => o.Target is null))];
    }

    private static bool IsByWordOnly(Finding skipped) =>
        skipped.SkipReason is { Kind: SkipReasonKind.PossiblyOwnedByOtherProgram } reason && reason.Programs.All(IsByWordOnly);

    /// <summary>Only a word of the name speaks for the program - no exact name or publisher, path, exe, product code or package.</summary>
    internal static bool IsByWordOnly(ConflictingProgram program) => program.Evidence.All(e => e.Kind == EvidenceKind.NameToken);

    /// <summary>FR-7: one candidate per normalized target; evidence of all, in order; group — Saves if any says so, else the minimum.</summary>
    private static IEnumerable<Candidate> Merge(IReadOnlyList<AllowedCandidate> allowed)
    {
        var order = new List<FindingTarget>();
        var groups = new Dictionary<FindingTarget, List<Candidate>>();
        foreach (var item in allowed)
        {
            if (!groups.TryGetValue(item.Target, out var list))
            {
                groups[item.Target] = list = [];
                order.Add(item.Target);
            }

            list.Add(item.Candidate);
        }

        foreach (var target in order)
        {
            var list = groups[target];
            // F-034 FR-2: a startup entry found again by another provider stays ONE row "Startup".
            var group = list.Any(c => c.Group == FindingGroup.Saves) ? FindingGroup.Saves
                : list.Any(c => c.Group == FindingGroup.Startup) ? FindingGroup.Startup : list.Min(c => c.Group);
            yield return new Candidate(target, group, list.SelectMany(c => c.Evidence), list.SelectMany(c => c.ReferencedPaths),
                list.Max(c => c.SizeBytes), list.Select(c => c.Skip).FirstOrDefault(s => s is not null)); // F-070: any provider skip wins
        }
    }

    /// <summary>FR-9: the deepest target root containing the path; otherwise (or among several) the strongest evidence, a tie —
    /// the first additional. O-1 (P-04 safety): a primary given by the path yields to an additional with evidence at least as strong.</summary>
    private static RemovalTarget Attribute(Candidate candidate, RemovalTargets targets, ForeignInstallIndex? index)
    {
        if (candidate.Target is FileSystemTarget file && index is not null)
        {
            var byPath = index.GetOwners(file.Path).Programs
                .Where(p => p.Target is not null && targets.Contains(p.Target))
                .Select(p => p.Target!)
                .Distinct()
                .OrderBy(targets.IndexOf)
                .ToList();
            if (byPath.Count == 1)
            {
                var owner = byPath[0];
                if (!owner.IsAdditional)
                {
                    var primaryStrength = Strength(candidate, owner);
                    var challenger = Strongest(candidate, targets.Additional);
                    if (challenger is not null && Strength(candidate, challenger) >= primaryStrength)
                    {
                        return challenger;
                    }
                }

                return owner;
            }

            if (byPath.Count > 1)
            {
                return Strongest(candidate, byPath)!;
            }
        }

        return Strongest(candidate, targets.All)!;
    }

    /// <summary>Max strength; a tie goes to the first additional in order (else the primary). null for an empty list.</summary>
    private static RemovalTarget? Strongest(Candidate candidate, IReadOnlyList<RemovalTarget> among)
    {
        RemovalTarget? best = null;
        var bestStrength = -1;
        foreach (var target in among)
        {
            var strength = Strength(candidate, target);
            if (strength > bestStrength || (strength == bestStrength && best is { IsAdditional: false } && target.IsAdditional))
            {
                best = target;
                bestStrength = strength;
            }
        }

        return best;
    }

    /// <summary>Max confidence of the target's own evidence; 0 when it has none.</summary>
    private static int Strength(Candidate candidate, RemovalTarget target)
    {
        var max = 0;
        foreach (var evidence in candidate.Evidence)
        {
            if (evidence.Program.Equals(target.Program) && (int)evidence.Confidence > max)
            {
                max = (int)evidence.Confidence;
            }
        }

        return max;
    }

    /// <summary>FR-8: the parent is the nearest finding of the SAME owner and the same skipped state (F-082 FR-5: a skipped child leaves a
    /// selectable parent and goes to the skipped group) (folder for a file/folder inside; key for a subkey or a value).
    /// Children are attached bottom-up; FR-15 order on every level.</summary>
    private static ImmutableArray<Finding> Nest(List<Finding> findings, RemovalTargets targets)
    {
        var folders = new Dictionary<(RemovalTarget, bool, NormalizedPath), int>();
        var keys = new Dictionary<(RemovalTarget, bool, RegistryPath), int>();
        for (var i = 0; i < findings.Count; i++)
        {
            switch (findings[i].Target)
            {
                case FileSystemTarget { IsDirectory: true } folder:
                    folders.TryAdd((findings[i].Owner, findings[i].SkipReason is not null, folder.Path), i);
                    break;
                case RegistryKeyTarget key:
                    keys.TryAdd((findings[i].Owner, findings[i].SkipReason is not null, key.Key), i);
                    break;
            }
        }

        var parent = new int[findings.Count];
        var depth = new int[findings.Count];
        for (var i = 0; i < findings.Count; i++)
        {
            var owner = findings[i].Owner;
            var skipped = findings[i].SkipReason is not null;
            parent[i] = -1;
            switch (findings[i].Target)
            {
                case FileSystemTarget file:
                    depth[i] = file.Path.Segments.Count;
                    for (var p = file.Path.Parent; p is not null; p = p.Parent)
                    {
                        if (folders.TryGetValue((owner, skipped, p), out var j))
                        {
                            parent[i] = j;
                            break;
                        }
                    }

                    break;
                case RegistryKeyTarget key:
                    depth[i] = key.Key.Segments.Count;
                    parent[i] = NearestKey(keys, owner, skipped, key.Key.Parent);
                    break;
                case RegistryValueTarget value:
                    depth[i] = value.Key.Segments.Count + 1;
                    parent[i] = NearestKey(keys, owner, skipped, value.Key);
                    break;
            }
        }

        // Deepest first: a node's children are complete before the node is attached to its own parent.
        var children = new List<Finding>?[findings.Count];
        var built = new Finding[findings.Count];
        var comparer = new FindingOrder(targets);
        foreach (var i in Enumerable.Range(0, findings.Count).OrderByDescending(i => depth[i]))
        {
            var finding = findings[i];
            if (children[i] is { } list)
            {
                list.Sort(comparer);
                finding = finding.WithChildren(list);
            }

            built[i] = finding;
            if (parent[i] >= 0)
            {
                (children[parent[i]] ??= []).Add(finding);
            }
        }

        var top = Enumerable.Range(0, findings.Count).Where(i => parent[i] < 0).Select(i => built[i]).ToList();
        top.Sort(comparer);
        return [.. top];
    }

    private static int NearestKey(Dictionary<(RemovalTarget, bool, RegistryPath), int> keys, RemovalTarget owner, bool skipped, RegistryPath? start)
    {
        for (var k = start; k is not null; k = k.Parent)
        {
            if (keys.TryGetValue((owner, skipped, k), out var j))
            {
                return j;
            }
        }

        return -1;
    }

    internal static ScanSummary Summarize(ImmutableArray<Finding> top)
    {
        int high = 0, medium = 0, low = 0;
        var stack = new Stack<Finding>(top);
        while (stack.TryPop(out var finding))
        {
            switch (finding.Confidence)
            {
                case Confidence.High:
                    high++;
                    break;
                case Confidence.Medium:
                    medium++;
                    break;
                default:
                    low++;
                    break;
            }

            foreach (var child in finding.Children)
            {
                stack.Push(child);
            }
        }

        return new ScanSummary(high, medium, low);
    }

    /// <summary>The target as text for ordering and logs: path, canonical (physical) key, key + value name, identifiers.</summary>
    internal static string Describe(FindingTarget target) => target switch
    {
        FileSystemTarget file => file.Path.Value,
        RegistryKeyTarget key => KeyText(key.Key),
        RegistryValueTarget value => $@"{KeyText(value.Key)}\{value.ValueName}",
        AssociationResetTarget reset => $@"{KeyText(reset.ExtensionKey)}\{reset.ProgId}",
        ServiceTarget service => service.ServiceName,
        ScheduledTaskTarget task => task.TaskPath,
        FirewallRuleTarget rule => rule.RuleId,
        _ => target.ToString() ?? string.Empty,
    };

    private static string KeyText(RegistryPath key) =>
        key.PhysicalSubKey.Length == 0 ? RegistryPath.HiveName(key.Hive) : $@"{RegistryPath.HiveName(key.Hive)}\{key.PhysicalSubKey}";

    /// <summary>FR-15: owner (primary, then additionals in order) → group → target text (ignore case, then ordinal) → kind.</summary>
    private sealed class FindingOrder(RemovalTargets targets) : IComparer<Finding>
    {
        public int Compare(Finding? x, Finding? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null || y is null)
            {
                return x is null ? -1 : 1;
            }

            var result = targets.IndexOf(x.Owner).CompareTo(targets.IndexOf(y.Owner));
            if (result == 0)
            {
                result = x.Group.CompareTo(y.Group);
            }

            if (result == 0)
            {
                var a = Describe(x.Target);
                var b = Describe(y.Target);
                result = StringComparer.OrdinalIgnoreCase.Compare(a, b);
                if (result == 0)
                {
                    result = string.CompareOrdinal(a, b);
                }
            }

            return result != 0 ? result : string.CompareOrdinal(x.Target.GetType().Name, y.Target.GetType().Name);
        }
    }
}
