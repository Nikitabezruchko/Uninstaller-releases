using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-027 FR-9, ADR-003 p.6 (ed. 3): records that are part of a target, one level from it (not transitive), computed once at capture.
/// (a) a registration's ParentKeyName equals the KeyName of a registration of the target in the SAME hive (scope);
/// (b) a shared ProductCode; (c) a shared UpgradeCode AND the record is hidden (SystemComponent or no DisplayName) — a visible
/// program with the same UpgradeCode stays foreign (F-027 R-1).
/// </summary>
internal static class RelatedPrograms
{
    public static List<InstalledProgram> Find(
        InstalledProgram target,
        IEnumerable<InstalledProgram> candidates,
        Func<InstalledProgram, IReadOnlyCollection<string>> productCodes,
        MsiUpgradeCodes upgradeCodes)
    {
        var keys = Registrations(target)
            .Where(d => !string.IsNullOrWhiteSpace(d.KeyName))
            .Select(d => (d.Scope, d.KeyName!))
            .ToHashSet(new ScopedNameComparer());
        var codes = productCodes(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var upgrades = codes.SelectMany(upgradeCodes.Find).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var related = new List<InstalledProgram>();
        foreach (var candidate in candidates)
        {
            if (candidate.Id == target.Id)
            {
                continue;
            }

            var isChild = Registrations(candidate).Any(d => !string.IsNullOrWhiteSpace(d.ParentKeyName) && keys.Contains((d.Scope, d.ParentKeyName!)));
            var candidateCodes = productCodes(candidate);
            var sharesProduct = candidateCodes.Any(codes.Contains);
            var sharesUpgrade = upgrades.Count > 0 && IsHidden(candidate) && candidateCodes.SelectMany(upgradeCodes.Find).Any(upgrades.Contains);
            if (isChild || sharesProduct || sharesUpgrade)
            {
                related.Add(candidate);
            }
        }

        return related;
    }

    /// <summary>SystemComponent ≠ 0 in any registration or no DisplayName (design decision 4).</summary>
    private static bool IsHidden(InstalledProgram program) =>
        string.IsNullOrWhiteSpace(program.Data.DisplayName) || Registrations(program).Any(d => d.SystemComponent);

    private static IEnumerable<ProgramData> Registrations(InstalledProgram program) =>
        (program.Registrations.IsDefault ? [] : program.Registrations).Append(program.Data);

    private sealed class ScopedNameComparer : IEqualityComparer<(InstallScope Scope, string Name)>
    {
        public bool Equals((InstallScope Scope, string Name) x, (InstallScope Scope, string Name) y) =>
            x.Scope == y.Scope && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((InstallScope Scope, string Name) obj) =>
            HashCode.Combine(obj.Scope, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
