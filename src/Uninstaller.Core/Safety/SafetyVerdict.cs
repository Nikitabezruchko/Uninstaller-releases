using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Safety;

/// <summary>Number of the SAFETY.md rule a verdict refers to. <see cref="SafetyRuleIdExtensions.ToCode"/> gives "S-03".</summary>
public enum SafetyRuleId
{
    S03 = 3,
    S04 = 4,
    S05 = 5,
    S09 = 9,
    S12 = 12,
    S13 = 13,
    S19 = 19,
}

public static class SafetyRuleIdExtensions
{
    /// <summary>"S-03", "S-19" — for logs and reports.</summary>
    public static string ToCode(this SafetyRuleId id) => $"S-{(int)id:00}";
}

/// <summary>Code of the reason of a verdict (F-008 FR-1): data, not UI text.</summary>
public enum SafetyReason
{
    None = 0,

    /// <summary>FR-4: exception / unreadable state / missing required known folder / unknown target kind.</summary>
    CheckFailed,

    // ---- S-19 ----

    /// <summary>The path or key cannot be normalized; <see cref="SafetyVerdict.PathReason"/> has the F-007 code.</summary>
    NotNormalizable,

    /// <summary>FR-20: empty or whitespace service/task/firewall identifier.</summary>
    EmptyIdentifier,

    /// <summary>A folder on the path has two or more entries whose names are equal ignoring case (ADR-010 p.3).</summary>
    AmbiguousCaseName,

    // ---- S-03 ----
    VolumeRoot,

    /// <summary>The target equals a protected path or is its ancestor.</summary>
    ProtectedFolder,

    /// <summary>The target is inside a whole-protected tree (FR-10).</summary>
    InsideProtectedFolder,
    VolumeRootFile,

    /// <summary>FR-12.</summary>
    QuarantineMarker,

    /// <summary>FR-13.</summary>
    DriveAlias,

    /// <summary>FR-23 only.</summary>
    NotOnSystemVolume,

    /// <summary>FR-23 only.</summary>
    InsideQuarantine,

    // ---- S-04 ----
    OutsideAllowedSubtrees,
    ProtectedKey,
    ProtectedKeyDefaultValue,
    ExtensionKey,
    InvalidAssociationReset,
    SystemRegistryLink,
    RegistryLink,
    LinkInRegistryPath,

    // ---- S-13 ----
    ReparsePointInPath,

    /// <summary>FR-23 only (as a quarantine folder a link is never acceptable).</summary>
    TargetIsReparsePoint,

    // ---- S-05 (F-027) ----

    /// <summary>FR-17: no foreign-install index in the context — fail-closed.</summary>
    IndexUnavailable,

    /// <summary>No owner of the deepest root containing the path is a removal target; <see cref="SafetyVerdict.Programs"/> — the owners.</summary>
    InsideForeignRoot,

    /// <summary>A folder contains the root of another program (foreign or another target); <see cref="SafetyVerdict.Programs"/> — those programs.</summary>
    ContainsOtherProgramRoot,

    // ---- S-09 (F-029) ----

    /// <summary>The SharedDLLs counter of the file is above 1 or not a number.</summary>
    SharedDll,

    /// <summary>The file is the key path of a Windows Installer component with a client product outside the targets;
    /// <see cref="SafetyVerdict.Programs"/> — the known client programs.</summary>
    SharedMsiComponent,

    // ---- S-12 ----
    UnsupportedVolume,
}

/// <summary>What an allowed target is with respect to links: only the link itself is removed (FR-22, FR-24).</summary>
public enum TargetLinkKind
{
    None,
    ReparsePoint,
    RegistryLink,
}

/// <summary>Decision of <see cref="SafetyGuard"/> about one target.</summary>
public sealed record SafetyVerdict
{
    public required bool IsAllowed { get; init; }

    /// <summary>Null iff allowed.</summary>
    public SafetyRuleId? Rule { get; init; }

    /// <summary>None iff allowed.</summary>
    public SafetyReason Reason { get; init; }

    /// <summary>The F-007 code for <see cref="SafetyReason.NotNormalizable"/>; None otherwise.</summary>
    public PathRejectReason PathReason { get; init; }

    /// <summary>Data: the protected path/key, the link, the failing entry (not UI text).</summary>
    public string? Subject { get; init; }

    /// <summary>For allowed link targets: only the link is removed, never what it points to.</summary>
    public TargetLinkKind TargetLink { get; init; }

    /// <summary>The normalized target the verdict is about; null if it could not be normalized.</summary>
    public FindingTarget? Target { get; init; }

    /// <summary>S-05: owners of the foreign root (InsideForeignRoot) or the programs whose roots are inside the folder
    /// (ContainsOtherProgramRoot) — F-082 and the diagnostic log need them. Empty otherwise.</summary>
    public ImmutableArray<ProgramId> Programs { get; init; } = ImmutableArray<ProgramId>.Empty;

    public static SafetyVerdict Allow(FindingTarget target, TargetLinkKind link = TargetLinkKind.None)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new() { IsAllowed = true, Target = target, TargetLink = link };
    }

    /// <exception cref="ArgumentOutOfRangeException">reason is None.</exception>
    public static SafetyVerdict Reject(SafetyRuleId rule, SafetyReason reason, string? subject = null)
    {
        if (reason == SafetyReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "A rejection needs a reason.");
        }

        return new() { IsAllowed = false, Rule = rule, Reason = reason, Subject = subject };
    }
}
