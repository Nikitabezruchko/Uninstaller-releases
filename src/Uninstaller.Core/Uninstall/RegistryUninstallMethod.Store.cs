using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-046: a Store program is removed by the package service for the process user only (FR-1). Its UninstallString
/// is never used.</summary>
public sealed partial class RegistryUninstallMethod
{
    private enum PackageStanding
    {
        Removable,
        Absent,
        Changed,
        Protected,
        Unavailable,
        Unknown,
    }

    private static bool IsStore(InstalledProgram program) =>
        program.SourceId == StoreProgramSource.SourceId && program.Data.InstallerType == InstallerType.Store;

    private static bool HasPackage(InstalledProgram program) =>
        !string.IsNullOrEmpty(program.Data.PackageFamilyName) && !string.IsNullOrEmpty(program.Data.PackageFullName);

    /// <summary>FR-2: the registration as it is now, from the raw enumeration — <see cref="StorePackageSelector"/> alone drops
    /// system packages, which must not look like absent ones. Anything unclear is <see cref="PackageStanding.Unknown"/>.</summary>
    private async Task<PackageStanding> InspectPackageAsync(InstalledProgram program, CancellationToken ct)
    {
        var family = program.Data.PackageFamilyName!;
        try
        {
            var (registered, unreadable) = await ReadFamilyAsync(family, ct).ConfigureAwait(false);
            if (registered.Count == 0) return unreadable ? PackageStanding.Unknown : PackageStanding.Absent;
            if (registered.Any(x => x.Package!.Health == PackageHealth.Unavailable)) return PackageStanding.Unavailable;
            if (unreadable || registered.Any(x => x.Package!.Health == PackageHealth.Servicing
                    || x.Package.Signature == PackageSignature.Unknown))
            {
                return PackageStanding.Unknown;
            }

            if (registered.Any(x => x.Package!.Signature == PackageSignature.System)
                || await packages.GetIsRemovalBlockedAsync(family, ct).ConfigureAwait(false))
            {
                return PackageStanding.Protected;
            }

            // F-019 FR-2, FR-3: the package the catalog would show now must be the one the user selected.
            var current = StorePackageSelector.Select(registered, time.LocalTimeZone, log).SingleOrDefault()?.Data;
            return current is not null && current.PackageFullName == program.Data.PackageFullName
                && current.Version == program.Data.Version && current.Architecture == program.Data.Architecture
                ? PackageStanding.Removable
                : PackageStanding.Changed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Cannot verify the Store package family {Family}", family);
            return PackageStanding.Unknown;
        }
    }

    /// <summary>The entries of one family, and whether an unreadable entry may belong to it.</summary>
    private async Task<(List<PackageEntry> Registered, bool Unreadable)> ReadFamilyAsync(string family, CancellationToken ct)
    {
        var entries = await packages.GetInstalledPackagesAsync(ct).ConfigureAwait(false);
        return (
            entries.Where(x => string.Equals(x.Package?.FamilyName, family, StringComparison.OrdinalIgnoreCase)).ToList(),
            entries.Any(x => x.Package is null && FamilyOf(x.FullName) is var other
                && (other is null || string.Equals(other, family, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>Name_Version_Architecture_ResourceId_PublisherId → Name_PublisherId; null when the name says nothing.</summary>
    private static string? FamilyOf(string? fullName) =>
        fullName?.Split('_') is { Length: 5 } parts && parts[0].Length > 0 && parts[4].Length > 0 ? parts[0] + "_" + parts[4] : null;

    /// <summary>FR-3: true only when a successful read shows that nothing of the family is registered.</summary>
    private async Task<bool> PackageGoneAsync(InstalledProgram program, CancellationToken ct)
    {
        try
        {
            var (registered, unreadable) = await ReadFamilyAsync(program.Data.PackageFamilyName!, ct).ConfigureAwait(false);
            return registered.Count == 0 && !unreadable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Cannot verify the removal of the Store package family {Family}", program.Data.PackageFamilyName);
            return false;
        }
    }

    private static NativeReason? Refusal(PackageStanding standing) => standing switch
    {
        PackageStanding.Removable or PackageStanding.Absent => null,
        PackageStanding.Changed => NativeReason.PackageChanged,
        PackageStanding.Protected => NativeReason.PackageProtected,
        PackageStanding.Unavailable => NativeReason.PackageUnavailable,
        _ => NativeReason.PackageStateUnknown,
    };

    /// <summary>What would be removed: the full package name. An absent family passes — the run reports "already removed".</summary>
    private async Task<UninstallerCheck> CheckStoreAsync(InstalledProgram program, CancellationToken ct)
    {
        if (!HasPackage(program)) return new(null, NativeReason.UnknownRegistration);
        return Refusal(await InspectPackageAsync(program, ct).ConfigureAwait(false)) is { } reason
            ? new(null, reason)
            : new(program.Data.PackageFullName, null);
    }

    /// <summary>Null when the request may be sent.</summary>
    private async Task<NativeResult?> RefusePackageAsync(NativeResult initial, CancellationToken ct)
    {
        var standing = await InspectPackageAsync(initial.Program, ct).ConfigureAwait(false);
        return standing switch
        {
            PackageStanding.Removable => null,
            PackageStanding.Absent => initial with { Outcome = NativeOutcome.AlreadyRemoved, EntryGone = true },
            _ => initial with { Outcome = NativeOutcome.StartFailed, Reason = Refusal(standing) },
        };
    }

    private async Task<NativeResult> ExecuteStoreAsync(NativeResult initial, CancellationToken ct)
    {
        var program = initial.Program;
        if (!HasPackage(program))
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.UnknownRegistration };
        }

        if (await RefusePackageAsync(initial, ct).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var data = new Dictionary<string, string>();
        AddPackage(data, program);
        var started = new JournalEntry(JournalActionKind.UninstallerStarted, JournalResult.Ok)
        {
            Program = program.ForJournal(),
            OperationId = initial.OperationId,
            Data = data,
        };
        if (!await journal.TryWriteAsync(started, log).ConfigureAwait(false))
        {
            return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.JournalUnavailable, EntryGone = false };
        }

        try
        {
            if (await RefusePackageAsync(initial, ct).ConfigureAwait(false) is { } late)
            {
                return late;
            }

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinishAsync(initial with { Outcome = NativeOutcome.UserCancelled }).ConfigureAwait(false);
            throw;
        }

        var start = time.GetTimestamp();
        TimeSpan? elapsed = null;
        try
        {
            var removal = await remover.RemoveForCurrentUserAsync(program.Data.PackageFullName!, ct).ConfigureAwait(false);
            elapsed = time.GetElapsedTime(start);
            var result = initial with { Elapsed = elapsed.Value, SystemError = removal.ErrorCode };

            // FR-3: a failed operation is never a confirmed success, whatever the registration says.
            if (!removal.Succeeded)
            {
                return result with
                {
                    Outcome = NativeOutcome.Error,
                    Reason = NativeReason.SystemError,
                    EntryGone = await PackageGoneAsync(program, CancellationToken.None).ConfigureAwait(false),
                };
            }

            var gone = await PollAsync(() => PackageGoneAsync(program, ct), ct).ConfigureAwait(false);
            return result with { Outcome = gone ? NativeOutcome.Removed : NativeOutcome.Unconfirmed, EntryGone = gone };
        }
        catch (PackageRemovalNotSentException)
        {
            await FinishAsync(initial with { Outcome = NativeOutcome.UserCancelled }).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Windows may still be removing the package; no second request is sent.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "The removal of the Store package {Package} failed", program.Data.PackageFullName);
            return initial with
            {
                Outcome = NativeOutcome.Error,
                Reason = NativeReason.SystemError,
                SystemError = ex.HResult,
                Elapsed = time.GetElapsedTime(start),
                EntryGone = await PackageGoneAsync(program, CancellationToken.None).ConfigureAwait(false),
            };
        }

        return initial with
        {
            Outcome = NativeOutcome.WaitStopped,
            Elapsed = elapsed ?? time.GetElapsedTime(start),
            EntryGone = await PackageGoneAsync(program, CancellationToken.None).ConfigureAwait(false),
        };
    }

    /// <summary>FR-3: reads only. A failed operation stays failed; otherwise the registration decides.</summary>
    private Task<NativeResult> RecheckStoreAsync(NativeResult previous, CancellationToken ct) => Task.Run(
        async () =>
        {
            var gone = await PackageGoneAsync(previous.Program, ct).ConfigureAwait(false);
            var outcome = gone && previous.Outcome is NativeOutcome.Unconfirmed or NativeOutcome.WaitStopped
                ? NativeOutcome.Removed
                : previous.Outcome;
            return await FinishAsync(previous with { Outcome = outcome, EntryGone = gone }).ConfigureAwait(false);
        },
        ct);

    private static void AddPackage(Dictionary<string, string> data, InstalledProgram program)
    {
        data["packageFamilyName"] = program.Data.PackageFamilyName ?? string.Empty;
        data["packageFullName"] = program.Data.PackageFullName ?? string.Empty;
    }
}
