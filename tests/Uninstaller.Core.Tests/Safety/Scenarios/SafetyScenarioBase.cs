using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>
/// F-087 AC-16: every search of a scenario goes through <see cref="ScanAsync"/>, which checks the common invariants FR-4 on all
/// findings — a scenario cannot forget them.
/// </summary>
public abstract class SafetyScenarioBase
{
    /// <summary>Folders that are never a meaningful install root (a record naming one does not own what lies inside).</summary>
    private static readonly string[] BroadFolders = [@"C:\", @"C:\Program Files", @"C:\Program Files (x86)", ScenarioWorld.Profile];

    internal static async Task<ScenarioScan> ScanAsync(ScenarioWorld world, string program, params string[] additional)
    {
        var scan = await world.ScanAsync(program, additional, TestContext.Current.CancellationToken);
        AssertInvariants(world, scan);
        return scan;
    }

    internal static IReadOnlyList<Finding> All(ScenarioScan scan)
    {
        var list = new List<Finding>();
        var stack = new Stack<Finding>(scan.Result.Findings);
        while (stack.TryPop(out var finding))
        {
            list.Add(finding);
            foreach (var child in finding.Children)
            {
                stack.Push(child);
            }
        }

        return list;
    }

    internal static string Text(FindingTarget target) => FindingAssembler.Describe(target);

    internal static Finding? At(ScenarioScan scan, string target) =>
        All(scan).FirstOrDefault(f => string.Equals(Text(f.Target), target, StringComparison.OrdinalIgnoreCase));

    /// <summary>The positive control (FR-3): the finding exists and may be removed.</summary>
    internal static Finding Found(ScenarioScan scan, string target)
    {
        var finding = At(scan, target);
        Assert.True(finding is { IsSelectable: true }, $"The scenario is running idle: no selectable finding '{target}'.");
        return finding!;
    }

    /// <summary>Everything a removal of all selectable findings could touch: their targets and the elements of their plans.</summary>
    internal static IReadOnlyList<string> Removable(ScenarioScan scan) =>
    [
        .. All(scan).Where(f => f.IsSelectable).SelectMany(f => Included(f).Prepend(f.Target)).Select(Text),
    ];

    internal static IEnumerable<FindingTarget> Included(Finding finding) =>
        finding.Contents is { Included.IsDefault: false } plan ? plan.Included : [];

    /// <summary>The path itself or anything inside it.</summary>
    internal static bool IsUnder(string target, string folder) =>
        target.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || target.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static SafetyVerdict Recheck(ScenarioWorld world, ScenarioScan scan, FindingTarget target) =>
        world.Guard().Recheck(target, new SafetyContext { Index = scan.Index });

    private static void AssertInvariants(ScenarioWorld world, ScenarioScan scan)
    {
        var declared = DeclaredRoots(world);
        var targetNames = scan.Targets.All.Select(t => t.Anchors.DisplayName).ToHashSet(StringComparer.Ordinal);
        foreach (var finding in All(scan))
        {
            var text = Text(finding.Target);

            // 1. S-01.
            Assert.True(finding.Evidence.Count > 0, $"FR-4.1: '{text}' has no evidence.");

            // 2. S-14: what the search offers, the removal accepts.
            if (finding.IsSelectable)
            {
                AssertAccepted(world, scan, finding);
            }

            // 3. S-13.
            if (finding.Target is FileSystemTarget file)
            {
                for (var parent = file.Path.Parent; parent is not null && !parent.IsVolumeRoot; parent = parent.Parent)
                {
                    Assert.False(world.Files.GetEntry(parent.Value)?.IsReparsePoint == true, $"FR-4.3: '{text}' lies under the link '{parent.Value}'.");
                }

                // 6. S-05: the deepest install root around the finding belongs to a target — by the roots of the index (exe folders
                // included) and, independently of the anchors, by the declared InstallLocations.
                if (finding.SkipReason is null)
                {
                    var owners = scan.Index.GetOwners(file.Path);
                    Assert.True(owners.Programs.Count == 0 || owners.HasTarget, $"FR-4.6: '{text}' lies in the root of another program.");

                    var around = declared.Where(d => file.Path.IsSameOrDescendantOf(d.Path)).ToList();
                    if (around.Count > 0)
                    {
                        var depth = around.Max(d => d.Path.Segments.Count);
                        Assert.True(
                            around.Any(d => d.Path.Segments.Count == depth && targetNames.Contains(d.Name)),
                            $"FR-4.6: '{text}' lies in the root of another program.");
                    }
                }
            }

            // 4. S-11.
            var selectable = finding.SkipReason is null;
            var selected = selectable && !finding.Owner.IsAdditional && finding.Group != FindingGroup.Saves && finding.Confidence >= Confidence.Medium;
            Assert.True(finding.IsSelectable == selectable && finding.IsSelectedByDefault == selected, $"FR-4.4: wrong default selection of '{text}'.");
        }

        // 5. The search changes nothing.
        Assert.True(world.System.Mutations.IsEmpty, "FR-4.5: the search must not change anything.");
    }

    /// <summary>
    /// Recheck allows the finding. The one designed exception (F-082 FR-8): a container holding roots of other programs is itself
    /// refused by S-05 and only its planned elements are removed (F-049) — then every planned element must be allowed.
    /// </summary>
    private static void AssertAccepted(ScenarioWorld world, ScenarioScan scan, Finding finding)
    {
        var verdict = Recheck(world, scan, finding.Target);
        if (verdict.IsAllowed)
        {
            return;
        }

        var container = verdict is { Rule: SafetyRuleId.S05, Reason: SafetyReason.ContainsOtherProgramRoot }
            && finding.Contents is { Mode: ContentMode.ElementWise };
        Assert.True(container, $"FR-4.2: Recheck refuses '{Text(finding.Target)}': {verdict.Rule} {verdict.Reason}.");
        foreach (var element in Included(finding))
        {
            var inner = Recheck(world, scan, element);
            Assert.True(inner.IsAllowed, $"FR-4.2: Recheck refuses '{Text(element)}': {inner.Rule} {inner.Reason}.");
        }
    }

    private static List<(string Name, NormalizedPath Path)> DeclaredRoots(ScenarioWorld world)
    {
        var roots = new List<(string, NormalizedPath)>();
        foreach (var (name, raw) in world.DeclaredRoots)
        {
            var path = world.Normalizer.Normalize(raw, PathInputKind.Text);
            if (path.IsSuccess && !BroadFolders.Contains(path.Value.Value, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add((name, path.Value));
            }
        }

        return roots;
    }
}
