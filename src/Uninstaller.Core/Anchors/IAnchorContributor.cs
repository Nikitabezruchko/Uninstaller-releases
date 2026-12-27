using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-027 FR-14: a pluggable source of extra anchors (AppID — F-072) and of extra foreign roots (launcher libraries — F-063/F-068).
/// Synchronous (called on the pool inside <see cref="AnchorService"/>), read-only. It can only ADD: base anchors are never removed
/// or replaced. Every added path passes the same FR-7 checks. An exception drops the contribution and is logged.
/// </summary>
public interface IAnchorContributor
{
    string Id { get; }

    TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot);

    IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot);
}

/// <summary>Extra anchors and raw root paths (Text input) for one removal target.</summary>
public sealed record TargetContribution(IReadOnlyList<ExtraAnchor> Anchors, IReadOnlyList<string> Roots)
{
    public static TargetContribution None { get; } = new([], []);
}

/// <summary>An extra root (raw path, Text input) of a program of the snapshot. A program outside the snapshot or a removal target
/// (or its related record) is dropped and logged.</summary>
public sealed record ForeignRootContribution(ProgramId Program, string Path);
