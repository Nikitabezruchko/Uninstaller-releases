using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Abstractions;

public enum PackageKind
{
    Main,
    Framework,
    Resource,
    Optional,
}

public enum PackageSignature
{
    Unknown,
    None,
    Developer,
    Enterprise,
    Store,
    System,
}

public enum PackageArchitecture
{
    Neutral,
    X86,
    X64,
    Arm,
    Arm64,
    Unknown,
}

/// <summary>One installed Store (AppX/MSIX) package of the process user. Strings the platform could not read are null.</summary>
public sealed record PackageInfo(
    string FullName,
    string Name,
    string FamilyName,
    string PublisherId,
    Version Version,
    PackageArchitecture Architecture,
    PackageKind Kind,
    PackageSignature Signature,
    PackageHealth Health,
    string? DisplayName,
    string? PublisherDisplayName,
    string? InstallLocation,
    string? LogoPath,
    DateTimeOffset? InstalledAt);

/// <summary>One enumerated package: its data, or — when its properties could not be read — only the name and the error (F-019 FR-10).</summary>
public sealed record PackageEntry(PackageInfo? Package, string? FullName, string? Error);

/// <summary>Store packages, READ-ONLY (ADR-011 p.5: only Get*/Enumerate* members; removal is F-046's own interface).</summary>
public interface IPackageManager
{
    /// <summary>Packages of the process user. A platform failure (deployment service) throws; a failure of one package is an entry with <see cref="PackageEntry.Error"/>.</summary>
    Task<IReadOnlyList<PackageEntry>> GetInstalledPackagesAsync(CancellationToken ct);

    /// <summary>Whether Windows forbids removing the package family (F-046 FR-2). Throws when Windows cannot answer.</summary>
    Task<bool> GetIsRemovalBlockedAsync(string familyName, CancellationToken ct);
}
