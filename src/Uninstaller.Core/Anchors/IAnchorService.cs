using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>F-027 as seen by the uninstall workflow (F-054): the operations of <see cref="AnchorService"/>.</summary>
public interface IAnchorService
{
    /// <summary>Captures the removal targets with their anchors — before any step that may change the system.</summary>
    Task<RemovalTargets> CaptureTargetsAsync(CatalogSnapshot snapshot, ProgramId primary, IReadOnlyList<ProgramId> additional, CancellationToken ct);

    /// <summary>Builds the foreign-install index of <paramref name="snapshot"/>; any failure is an exception (fail-closed).</summary>
    Task<ForeignInstallIndex> BuildIndexAsync(CatalogSnapshot snapshot, RemovalTargets targets, CancellationToken ct);

    /// <summary>F-078: the index of EVERY program of the snapshot as foreign (no target) — to tell what a folder belongs to.</summary>
    Task<ForeignInstallIndex> BuildForeignOnlyIndexAsync(CatalogSnapshot snapshot, CancellationToken ct);
}
