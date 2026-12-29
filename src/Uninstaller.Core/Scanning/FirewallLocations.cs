using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-037: ONE definition of which firewall rules can be addressed and how the ownership is re-confirmed (FR-5), so the search and the
/// removal (F-052) cannot drift apart. The rule is only READ, the application path is only parsed. Pure apart from the normalizer and
/// the read-only abstractions. Thread-safe.
/// </summary>
internal static class FirewallLocations
{
    public static string DirectionText(FirewallDirection direction) => direction == FirewallDirection.In ? "In" : "Out";

    public static string ActionText(bool allow) => allow ? "Allow" : "Block";

    public static string ProfilesText(int profiles) => profiles.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string EnabledText(bool enabled) => enabled ? "Enabled" : "Disabled";

    /// <summary>The system compares names without case; a trailing space does not make another name for us either (FR-2).</summary>
    public static bool SameName(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>FR-2: the system addresses a rule by its name only, and the name is compared without case. True when the pass can prove
    /// that completeness: EVERY entry (foreign, disabled, policy, unreadable) has a readable name. Otherwise nothing is addressable.</summary>
    public static bool AllNamesKnown(IReadOnlyList<FirewallRuleRead> reads) => reads.All(r => !string.IsNullOrWhiteSpace(r.Name));

    /// <summary>P-105: the entries of each name (trimmed, without case).</summary>
    public static IEnumerable<List<FirewallRuleRead>> ByName(IReadOnlyList<FirewallRuleRead> reads) =>
        reads.Where(r => !string.IsNullOrWhiteSpace(r.Name)).GroupBy(r => r.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.ToList());

    /// <summary>P-105: what the ownership of one rule was proved by, as one comparable text.</summary>
    public static string ProofText(string application, string direction, string action, string profiles, string enabled) =>
        JsonSerializer.Serialize(new[] { application, direction, action, profiles, enabled });

    public static string ProofText(FirewallRuleDefinition rule) =>
        ProofText(rule.ApplicationName ?? string.Empty, DirectionText(rule.Direction), ActionText(rule.Allow), ProfilesText(rule.Profiles), EnabledText(rule.Enabled));

    /// <summary>The rules of a name as one text: the same set (with repetitions) gives the same text, in any order.</summary>
    public static string ProofSet(IEnumerable<string> proofs) => string.Join('\n', proofs.Order(StringComparer.Ordinal));

    /// <summary>FR-1: may this rule be offered at all? Local, with a plain (not indirect) name, no package, and an application path.
    /// Everything else (a policy or unknown origin, "all applications", a service or package alone) proves nothing.</summary>
    public static bool IsAddressable(FirewallRuleDefinition rule) =>
        rule.Source == FirewallRuleSource.Local && !rule.HasPackage
        && !string.IsNullOrWhiteSpace(rule.Name) && !rule.Name.StartsWith('@') && rule.Name == rule.Name.Trim();

    /// <summary>FR-1/FR-3: the ONE executable of the application path (a bare path, no arguments; "all applications", empty, relative,
    /// per-user or unknown variables, a second path — null). The firewall service expands variables in the system context.</summary>
    public static NormalizedPath? ExeOf(string? application, PathNormalizer normalizer)
    {
        var text = application?.Trim();
        if (string.IsNullOrEmpty(text) || text is "*" || text.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return TaskLocations.QuotedCommandOf(text) is { } command ? ServiceLocations.ExeOf(command, normalizer) : null;
    }

    /// <summary>
    /// The ownership checks of F-052 on ONE fresh pass over ALL rules (the fresh index of the run): the entries of the name (also
    /// foreign, disabled and unreadable ones) are exactly the rules that were found (P-105: several may share it) — each still local,
    /// with the same application path (byte-equal), direction, action, profiles and state; EVERY exe binds to the owner, is no Windows
    /// file (S-03), no link nor behind one (S-13), has no foreign owner (S-05) and no other program claims it (S-06).
    /// Null = still ours; otherwise a reason code.
    /// </summary>
    public static string? Check(Finding finding, IReadOnlyList<FirewallRuleRead> fresh, ServiceChecks checks, IFileSystem files,
        ISystemEnvironment environment, PathNormalizer normalizer, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(finding);
        ArgumentNullException.ThrowIfNull(fresh);
        if (finding.Target is not FirewallRuleTarget target
            || finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.FirewallApplication) is not { } proof
            || !proof.Data.TryGetValue(EvidenceDataKeys.FirewallApplication, out var application)
            || !proof.Data.TryGetValue(EvidenceDataKeys.FirewallDirection, out var direction)
            || !proof.Data.TryGetValue(EvidenceDataKeys.FirewallAction, out var action)
            || !proof.Data.TryGetValue(EvidenceDataKeys.FirewallProfiles, out var profiles)
            || !proof.Data.TryGetValue(EvidenceDataKeys.FirewallEnabled, out var enabled))
        {
            return "MissingSafetyData";
        }

        if (!AllNamesKnown(fresh))
        {
            return "CheckFailed"; // uniqueness cannot be proved
        }

        // F-052 AC-2: a changed profile or state is another rule. P-105: the whole set of the name must be the found one.
        var found = proof.Data.TryGetValue(EvidenceDataKeys.FirewallRules, out var set)
            ? set
            : ProofText(application, direction, action, profiles, enabled);
        var same = fresh.Where(r => SameName(r.Name, target.RuleId)).ToList();
        if (same.Count is 0 or > FirewallRuleDetailsRead.MaxRulesPerName
            || same.Any(r => r.Definition is not { } d || !string.Equals(d.Name, target.RuleId, StringComparison.Ordinal) || !IsAddressable(d))
            || ProofSet(same.Select(r => ProofText(r.Definition!))) != found)
        {
            return "ObjectChanged"; // gone, another rule of the name, renamed, changed or not readable any more
        }

        var exes = new List<NormalizedPath>();
        foreach (var read in same)
        {
            if (ExeOf(read.Definition!.ApplicationName, normalizer) is not { } exe || !ShortcutBinding.Binds(checks.Index, finding.Owner, exe))
            {
                return "ObjectChanged";
            }

            if (!exes.Contains(exe))
            {
                exes.Add(exe);
            }
        }

        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
            || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
        {
            return "CheckFailed"; // S-03 cannot be judged: nothing goes
        }

        foreach (var exe in exes)
        {
            if (exe.IsSameOrDescendantOf(windows.Value))
            {
                return "S-03";
            }

            if (!ScanChecks.LinkFree(files, exe, log, "firewall") || !ScanChecks.TargetUsable(files, exe, log, "firewall"))
            {
                return "S-13";
            }

            if (checks.Index.GetOwners(exe).Programs.Any(o => o.Target is not null && o.Target != finding.Owner))
            {
                return "S-05";
            }

            if (checks.IsShared(exe))
            {
                return "S-09";
            }
        }

        return checks.Resolver.FindConflicts(new FirewallRuleTarget(target.RuleId), finding.Confidence, [.. exes]).IsEmpty ? null : "S-06";
    }
}
