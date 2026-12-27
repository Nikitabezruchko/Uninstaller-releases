namespace Uninstaller.Core.Abstractions;

/// <summary>What a registry key itself is with respect to registry symbolic links (REG_LINK).</summary>
public enum RegistryLinkKind
{
    /// <summary>Ordinary key.</summary>
    None = 0,

    /// <summary>Part of the Windows registry layout (<see cref="RegistrySystemLinks.IsSystemLink"/>): transparent for every
    /// operation, except DeleteKeyTree on the link itself.</summary>
    System,

    /// <summary>Any other link: never followed by any operation.</summary>
    Foreign,
}

/// <summary>Description of a registry key itself (ADR-009 p.6).</summary>
/// <param name="Link">What the key at the LAST segment itself is (it is described, not followed).</param>
/// <param name="LinkTarget">Raw SymbolicLinkValue as stored (e.g. "\REGISTRY\MACHINE\SOFTWARE\X"), data only — never used to
/// open anything except through <see cref="RegistrySystemLinks"/> validation. Null for None or when unreadable.</param>
/// <param name="LastWriteTimeUtc">Last write time of the key itself (not of its subkeys); null when it cannot be determined.</param>
public sealed record RegistryKeyInfo(RegistryLinkKind Link, string? LinkTarget, DateTimeOffset? LastWriteTimeUtc = null)
{
    public bool IsLink => Link != RegistryLinkKind.None;
}
