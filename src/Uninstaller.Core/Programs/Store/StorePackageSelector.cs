using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Store;

/// <summary>
/// F-019 FR-2…FR-8: which packages become programs and how their fields are filled. Pure and fast (1000 packages ≤ 100 ms).
/// Excluded: frameworks, resource and optional packages, system-signed packages (Developer-signed ones stay).
/// One program per PackageFamilyName: the highest version, then x64 &lt; neutral &lt; x86 &lt; the rest, then FullName (determinism).
/// </summary>
public static class StorePackageSelector
{
    private const string ResourcePrefix = "ms-resource:";

    public static IReadOnlyList<ProgramRecord> Select(IReadOnlyList<PackageEntry> entries, TimeZoneInfo localZone, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(localZone);
        ArgumentNullException.ThrowIfNull(log);
        var best = new Dictionary<string, PackageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry.Package is not { } package)
            {
                log.LogWarning("Store package {Package} was skipped: its properties cannot be read ({Error}).", entry.FullName ?? "?", entry.Error ?? "unknown error");
                continue;
            }

            if (package.Kind != PackageKind.Main || package.Signature == PackageSignature.System || string.IsNullOrEmpty(package.FamilyName))
            {
                continue;
            }

            if (!best.TryGetValue(package.FamilyName, out var current) || IsBetter(package, current))
            {
                best[package.FamilyName] = package;
            }
        }

        var records = new List<ProgramRecord>(best.Count);
        foreach (var package in best.Values)
        {
            records.Add(ToRecord(package, localZone));
        }

        return records;
    }

    private static bool IsBetter(PackageInfo candidate, PackageInfo current)
    {
        var byVersion = candidate.Version.CompareTo(current.Version);
        if (byVersion != 0)
        {
            return byVersion > 0;
        }

        var byRank = Rank(candidate.Architecture) - Rank(current.Architecture);
        return byRank != 0 ? byRank < 0 : string.CompareOrdinal(candidate.FullName, current.FullName) < 0;
    }

    private static int Rank(PackageArchitecture architecture) => architecture switch
    {
        PackageArchitecture.X64 => 0,
        PackageArchitecture.Neutral => 1,
        PackageArchitecture.X86 => 2,
        _ => 3,
    };

    private static ProgramRecord ToRecord(PackageInfo p, TimeZoneInfo localZone)
    {
        var data = new ProgramData
        {
            DisplayName = Localized(p.DisplayName) ?? p.Name,
            Publisher = Localized(p.PublisherDisplayName) ?? CertificateSubject.CommonName(p.PublisherId) ?? p.PublisherId,
            Version = p.Version.ToString(4),
            Architecture = p.Architecture switch
            {
                PackageArchitecture.X86 => ProgramArchitecture.X86,
                PackageArchitecture.X64 => ProgramArchitecture.X64,
                PackageArchitecture.Neutral => ProgramArchitecture.Neutral,
                PackageArchitecture.Arm or PackageArchitecture.Arm64 => ProgramArchitecture.Arm64,
                _ => ProgramArchitecture.Unknown,
            },
            InstallDate = p.InstalledAt is { } at ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, localZone).DateTime) : null,
            InstallLocation = string.IsNullOrWhiteSpace(p.InstallLocation) ? null : new RegText(p.InstallLocation, false),
            LogoPath = string.IsNullOrWhiteSpace(p.LogoPath) ? null : p.LogoPath,
            Scope = InstallScope.CurrentUser,
            InstallerType = InstallerType.Store,
            PackageFamilyName = p.FamilyName,
            PackageFullName = p.FullName,
            PackageState = p.Health,
        };
        return new ProgramRecord(ProgramIds.Store(p.FamilyName), StoreProgramSource.SourceId, "pfn:" + p.FamilyName.ToLowerInvariant(), 0, data, ImmutableArray<string>.Empty);
    }

    /// <summary>Null for empty text and for an unresolved "ms-resource:…" reference.</summary>
    private static string? Localized(string? text) =>
        string.IsNullOrWhiteSpace(text) || text.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase) ? null : text;
}
