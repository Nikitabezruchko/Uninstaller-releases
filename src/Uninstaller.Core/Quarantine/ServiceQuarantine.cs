using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

public enum ServiceQuarantineStatus
{
    /// <summary>The copy is verified and the service is gone.</summary>
    Quarantined,

    /// <summary>The service does not exist (nothing was written).</summary>
    Absent,

    /// <summary>Refused before the first write; <see cref="ServiceQuarantineResult.Reason"/> is the code.</summary>
    Refused,

    /// <summary>Not removed (the outcome Failed is in the manifest unless <see cref="ServiceQuarantineResult.StopOperation"/>).</summary>
    Failed,
}

/// <param name="Stopped">The service was stopped by this operation (a partial change, reported separately).</param>
/// <param name="StopOperation">The manifest could not be written: the whole operation stops.</param>
public sealed record ServiceQuarantineResult(ServiceQuarantineStatus Status, string? Reason = null, bool Stopped = false, bool StopOperation = false);

/// <summary>
/// F-050 (like <c>RegistryQuarantine</c>): one service into the quarantine — read → eligibility and ownership checks → Planned →
/// copy in services\&lt;n&gt;.json written and read back → [graceful stop → read again, checks again] → read again (byte-equal
/// to the copy) → delete → read → outcome. Everything before Planned only reads. THE ONLY caller of IServiceManager.StopAsync /
/// DeleteAsync (architecture test): they run only after a flushed Planned and a verified copy (S-12, S-14). The mode of the
/// operation is never looked at (FR-2: no copy, no change, also in the F-055 mode). Once started, the item runs to its outcome.
/// </summary>
internal static class ServiceQuarantine
{
    /// <summary>FR-3: the stop must be confirmed within this time.</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>FR-4: how long the service is looked for after the deletion. Windows takes the record away in the background.</summary>
    public static readonly TimeSpan GoneTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan GonePoll = TimeSpan.FromMilliseconds(200);

    /// <param name="validate">The ownership checks on a FRESH read (S-03, S-05, S-06, S-14); null = still ours, else the reason code.</param>
    public static async Task<ServiceQuarantineResult> RunAsync(
        QuarantineSession session, IServiceManager services, IFileSystem files, string name,
        Func<ServiceDetails, string?> validate, TimeSpan stopTimeout, TimeSpan goneTimeout)
    {
        // 1. Read and check (FR-1, FR-3): reads only.
        ServiceDetails? first;
        IReadOnlyList<string> dependents;
        try
        {
            first = await services.GetDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
            if (first is null)
            {
                return new(ServiceQuarantineStatus.Absent);
            }

            if (Refusal(first, name, validate) is { } refusal)
            {
                return new(ServiceQuarantineStatus.Refused, refusal);
            }

            dependents = await services.GetDependentsAsync(name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SystemIoException e)
        {
            return e.Kind == IoErrorKind.AccessDenied
                ? new(ServiceQuarantineStatus.Failed, "AccessDenied")
                : new(ServiceQuarantineStatus.Refused, "CheckFailed");
        }

        if (dependents.Count > 0)
        {
            return new(ServiceQuarantineStatus.Refused, "HasDependents");
        }

        // 2. Planned (FR-2), flushed, on the system volume; the copy in memory.
        var bytes = ServiceBackup.Encode(first);
        var plan = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.Service, first.Name, QuarantineSlotKind.Services, bytes.Length)
        {
            Data = new Dictionary<string, string> { ["schema"] = ServiceBackup.Schema.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            return failure.Kind == QuarantineFailureKind.ManifestWriteFailed
                ? new(ServiceQuarantineStatus.Failed, "ManifestWriteFailed", StopOperation: true)
                : new(ServiceQuarantineStatus.Failed, "QuarantineUnavailable");
        }

        // 3. The slot, then read back and compare (FR-2): no reliable copy — the service is not touched.
        try
        {
            files.WriteAllBytesAtomic(item.SlotPath!, bytes);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.ServiceBackupWriteFailed, e.Kind), "BackupFailed", false);
        }

        if (!Verify(files, item.SlotPath!, first))
        {
            return Finish(session, item, QuarantineReasons.ServiceBackupVerificationFailed, "BackupFailed", false);
        }

        // 4. The graceful stop, only after the copy (AC-1). A timeout or a refusal leaves the service as it is.
        var stopped = false;
        if (first.State != ServiceRunState.Stopped)
        {
            ServiceStopResult stop;
            try
            {
                stop = await services.StopAsync(name, stopTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SystemIoException e)
            {
                return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.ServiceStopFailed, e.Kind),
                    e.Kind == IoErrorKind.AccessDenied ? "AccessDenied" : "StopFailed", false);
            }

            switch (stop)
            {
                case ServiceStopResult.TimedOut:
                    return Finish(session, item, QuarantineReasons.ServiceStopTimedOut, "StopTimeout", false);
                case ServiceStopResult.Refused:
                    return Finish(session, item, QuarantineReasons.ServiceStopRefused, "StopRefused", false);
                case ServiceStopResult.Stopped:
                    stopped = true;
                    break;
                default:
                    break;
            }
        }

        // 5. The same checks again right before the deletion (FR-3): the object must be exactly the copied one, stopped.
        try
        {
            var current = await services.GetDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
            if (current is null)
            {
                // Gone while we worked, the copy is valid: "in quarantine" (FR-4 reading of the same situation).
                return Complete(session, item, QuarantineOutcome.Moved, null, ServiceQuarantineStatus.Absent, null, stopped);
            }

            if (current.MarkedForDeletion)
            {
                // Somebody else deleted it while we worked: it will disappear, so no outcome line, for the same reason as in step 7.
                return new(ServiceQuarantineStatus.Failed, "MarkedForDeletion", stopped);
            }

            var changed = current.State != ServiceRunState.Stopped
                || !ServiceBackup.Encode(current with { State = first.State }).AsSpan().SequenceEqual(bytes);
            var code = changed ? "ObjectChanged" : validate(current) is { } recheck ? recheck : null;
            if (code is null && (await services.GetDependentsAsync(name, CancellationToken.None).ConfigureAwait(false)).Count > 0)
            {
                code = "HasDependents";
            }

            if (code is not null)
            {
                return Finish(session, item, code, code, stopped);
            }
        }
        catch (SystemIoException)
        {
            return Finish(session, item, "CheckFailed", "CheckFailed", stopped);
        }

        // 6. The deletion — only here (S-12).
        try
        {
            await services.DeleteAsync(name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.ServiceDeleteFailed, e.Kind),
                e.Kind == IoErrorKind.AccessDenied ? "AccessDenied" : "DeleteFailed", stopped);
        }

        // 7. The outcome (FR-4): only "gone", read from the system, is an outcome. The call succeeded, so the service will disappear: at once,
        // when the last handle of it is closed, or at the restart. "Not removed" must never be recorded now: the copy could not be put back then.
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (await services.GetDetailsAsync(name, CancellationToken.None).ConfigureAwait(false) is null)
                {
                    return Complete(session, item, QuarantineOutcome.Moved, null, ServiceQuarantineStatus.Quarantined, null, stopped);
                }
            }
            catch (SystemIoException)
            {
                // Cannot tell: no outcome line — the reconciliation at the next start reads the system and decides (FR-4).
                return new(ServiceQuarantineStatus.Failed, "CheckFailed", stopped);
            }

            if (waiting.Elapsed >= goneTimeout)
            {
                // No outcome line: the item stays incomplete, and the reconciliation at every start writes "in quarantine" once the service
                // has really disappeared (the copy stays restorable), never before.
                return new(ServiceQuarantineStatus.Failed, "MarkedForDeletion", stopped);
            }

            await Task.Delay(GonePoll, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Eligibility (FR-1, FR-3, AC-2) and the ownership checks on one read. Null = may go on.</summary>
    internal static string? Refusal(ServiceDetails details, string name, Func<ServiceDetails, string?> validate)
    {
        if (!details.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || details.MarkedForDeletion)
        {
            return details.MarkedForDeletion ? "MarkedForDeletion" : "ObjectChanged";
        }

        if (details.Kind != ServiceKind.OwnProcess)
        {
            return "ObjectChanged"; // drivers (F-070) and shared-host services are never removed here
        }

        if (!ServiceTypes.IsPlainOwnProcess(details.ServiceType) || details.Unrestorable.Count > 0 || ServiceTypes.NeedsPassword(details.Account))
        {
            return "CannotRestoreFully";
        }

        return validate(details);
    }

    private static bool Verify(IFileSystem files, string slotPath, ServiceDetails expected)
    {
        try
        {
            return files.GetQuarantineSource(slotPath) is { IsReparsePoint: false, IsDirectory: false } && ServiceBackup.Matches(files.ReadAllBytes(slotPath), expected);
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    private static ServiceQuarantineResult Finish(QuarantineSession session, QuarantineItemHandle item, string manifestReason, string reason, bool stopped) =>
        Complete(session, item, QuarantineOutcome.Failed, stopped ? manifestReason + QuarantineReasons.StoppedSuffix : manifestReason,
            ServiceQuarantineStatus.Failed, reason, stopped);

    private static ServiceQuarantineResult Complete(
        QuarantineSession session, QuarantineItemHandle item, QuarantineOutcome outcome, string? manifestReason,
        ServiceQuarantineStatus status, string? reason, bool stopped)
    {
        // A refused Complete: the actual status is reported; the startup reconciliation writes the outcome.
        var failure = session.Complete(item, outcome, manifestReason);
        return new(status, status == ServiceQuarantineStatus.Quarantined ? null : reason, stopped, failure is not null);
    }
}
