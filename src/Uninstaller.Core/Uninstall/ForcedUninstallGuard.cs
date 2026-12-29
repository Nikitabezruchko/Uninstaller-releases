using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-057 FR-2: why the forced removal of a program is refused. Nothing is scanned or changed in any of these cases.</summary>
public enum ForcedRefusal
{
    /// <summary>The program is gone from the catalog or no longer what was shown / selected (the owner or the F-017 traits changed).</summary>
    Stale,

    /// <summary>S-15: a system component / a runtime, or a protected Store package.</summary>
    Protected,

    /// <summary>The target cannot be identified: no name or no anchor to search by.</summary>
    NotIdentifiable,

    /// <summary>It is not certain that the program has no uninstaller of its own (a failed check, a contradictory entry, a disconnected drive).</summary>
    Unclear,

    /// <summary>The Store package is temporarily unavailable or its state is unclear.</summary>
    StoreUnavailable,
}

/// <summary><paramref name="NativeAvailable"/>: the program's own uninstaller can be started, so it is not skipped unless it failed to start before (FR-2).</summary>
public sealed record ForcedAssessment(ForcedRefusal? Refusal, bool NativeAvailable)
{
    /// <summary>FR-17: there is no uninstaller at all - no command or no file. Narrower than "proven absent": one which is there but
    /// cannot be run by the application does not count.</summary>
    public bool UninstallerMissing { get; init; }
}

/// <summary>
/// F-057 FR-2: compares the program the user chose with the catalog as it is now, and refuses what must never be searched or removed.
/// Reads only (the uninstaller check does not start anything). Used before the dialog, before the first changing step and before the removal.
/// </summary>
public sealed class ForcedUninstallGuard(IUninstallerCheck check)
{
    /// <summary>The state that decides what may be removed; sizes, icons and the "broken" flag (a forced removal is meant for those) are not compared.</summary>
    internal static bool SameOwner(InstalledProgram fresh, InstalledProgram shown) =>
        fresh.Id == shown.Id && fresh.SourceId == shown.SourceId
        && (fresh.Traits & ~(ProgramTraits.Broken | ProgramTraits.New)) == (shown.Traits & ~(ProgramTraits.Broken | ProgramTraits.New))
        && fresh.LinkedKeys.AsSpan().SequenceEqual(shown.LinkedKeys.AsSpan())
        && fresh.Registrations.AsSpan().SequenceEqual(shown.Registrations.AsSpan())
        && fresh.Data.InstallerType == shown.Data.InstallerType && fresh.Data.ProductCode == shown.Data.ProductCode
        && fresh.Data.PackageFamilyName == shown.Data.PackageFamilyName && fresh.Data.PackageFullName == shown.Data.PackageFullName
        && fresh.Data.SystemComponent == shown.Data.SystemComponent;

    /// <summary>The cheap part of the checks, nothing is read: used for the hint to repeat a removal whose uninstaller did not start.</summary>
    public static bool IsOffered(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return !IsProtected(program) && !string.IsNullOrWhiteSpace(program.DisplayName);
    }

    private static bool IsProtected(InstalledProgram p) =>
        (p.Traits & (ProgramTraits.NoLeftoverSearch | ProgramTraits.System)) != 0 || p.Data.SystemComponent;

    public async Task<ForcedAssessment> AssessAsync(InstalledProgram shown, CatalogSnapshot current, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(current);
        if (current.Find(shown.Id) is not { } program || !SameOwner(program, shown))
        {
            return new(ForcedRefusal.Stale, false);
        }

        if (IsProtected(program) || IsProtected(shown))
        {
            return new(ForcedRefusal.Protected, false);
        }

        if (string.IsNullOrWhiteSpace(program.DisplayName))
        {
            return new(ForcedRefusal.NotIdentifiable, false);
        }

        var store = program.Data.InstallerType == InstallerType.Store;
        try
        {
            var result = await check.CheckAsync(program, ct).ConfigureAwait(false);
            if (!store)
            {
                // A missing file on a drive that cannot be read now proves nothing.
                // F-091: a package is removed only by its manager, whatever the check says.
                var absent = result.IsProvenAbsent && !program.Data.InstallerType.IsPackage()
                    && !(result.Reason == NativeReason.MissingFile && program.PathState == InstallPathState.NotVerified);
                return new(result.Found || absent ? null : ForcedRefusal.Unclear, result.Found)
                {
                    UninstallerMissing = absent && result.Reason is NativeReason.MissingCommand or NativeReason.MissingFile,
                };
            }

            return result.Reason switch
            {
                null => new(null, result.Found),
                NativeReason.PackageProtected => new(ForcedRefusal.Protected, false),
                NativeReason.PackageChanged => new(ForcedRefusal.Stale, false),
                _ => new(ForcedRefusal.StoreUnavailable, false),
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A check that cannot answer: for a Store package it is "unavailable" (never search by guess); otherwise the uninstaller is unknown.
            return new(store ? ForcedRefusal.StoreUnavailable : ForcedRefusal.Unclear, false);
        }
    }
}
