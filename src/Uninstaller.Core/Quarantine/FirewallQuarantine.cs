using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

public enum FirewallQuarantineStatus
{
    /// <summary>The copy is verified and the rule is gone.</summary>
    Quarantined,

    /// <summary>The rule does not exist (nothing was written).</summary>
    Absent,

    /// <summary>Refused before the first write; <see cref="FirewallQuarantineResult.Reason"/> is the code.</summary>
    Refused,

    /// <summary>Not removed (the outcome Failed is in the manifest unless <see cref="FirewallQuarantineResult.StopOperation"/>).</summary>
    Failed,
}

/// <param name="StopOperation">The manifest could not be written: the whole operation stops.</param>
public sealed record FirewallQuarantineResult(FirewallQuarantineStatus Status, string? Reason = null, bool StopOperation = false);

/// <summary>
/// F-052 (like <c>TaskQuarantine</c>): one rule into the quarantine — pass over ALL rules and details → eligibility and ownership checks →
/// Planned → copy in firewall\&lt;n&gt;.json written and read back → read again (byte-equal to the copy, checks again) → remove → pass →
/// outcome. Everything before Planned only reads. THE ONLY caller of IFirewall.RemoveAsync (architecture test): it runs only after a
/// flushed Planned and a verified copy (S-12, S-14) and only for a rule that is the ONLY one of its name. The mode of the operation is
/// never looked at (FR-2: no copy, no change, also in the F-055 mode). Never a group of rules, never a profile or a general setting.
/// Once started, the item runs to its outcome.
/// </summary>
internal static class FirewallQuarantine
{
    /// <param name="validate">The ownership checks on a FRESH pass over all rules (S-03, S-05, S-06, S-14); null = still ours, else the reason code.</param>
    public static async Task<FirewallQuarantineResult> RunAsync(
        QuarantineSession session, IFirewall firewall, IFileSystem files, string name, Func<IReadOnlyList<FirewallRuleRead>, string?> validate)
    {
        // 1. Read and check (FR-1, FR-3): reads only.
        FirewallRuleDetails first;
        try
        {
            var (reads, detail) = await ReadAsync(firewall, name).ConfigureAwait(false);
            if (IsAbsent(reads, name))
            {
                return new(FirewallQuarantineStatus.Absent);
            }

            if (Refusal(reads, detail, name, validate) is { } refusal)
            {
                return new(FirewallQuarantineStatus.Refused, refusal);
            }

            first = detail.Details!;
        }
        catch (SystemIoException e)
        {
            return e.Kind == IoErrorKind.AccessDenied
                ? new(FirewallQuarantineStatus.Failed, "AccessDenied")
                : new(FirewallQuarantineStatus.Refused, "CheckFailed");
        }

        // 2. Planned (FR-2), flushed, on the system volume; the copy in memory.
        var bytes = FirewallBackup.Encode(first.Data);
        var plan = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.FirewallRule, first.Data.Name, QuarantineSlotKind.Firewall, bytes.Length)
        {
            Data = new Dictionary<string, string> { ["schema"] = FirewallBackup.Schema.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            return failure.Kind == QuarantineFailureKind.ManifestWriteFailed
                ? new(FirewallQuarantineStatus.Failed, "ManifestWriteFailed", StopOperation: true)
                : new(FirewallQuarantineStatus.Failed, "QuarantineUnavailable");
        }

        // 3. The slot, then read back and compare (FR-2): no reliable copy — the rule is not touched.
        try
        {
            files.WriteAllBytesAtomic(item.SlotPath!, bytes);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.FirewallBackupWriteFailed, e.Kind), "BackupFailed");
        }

        if (!Verify(files, item.SlotPath!, first.Data))
        {
            return Finish(session, item, QuarantineReasons.FirewallBackupVerificationFailed, "BackupFailed");
        }

        // 4. The same checks again right before the removal (FR-1, FR-3): the object must be exactly the copied one.
        try
        {
            var (reads, detail) = await ReadAsync(firewall, name).ConfigureAwait(false);
            if (IsAbsent(reads, name))
            {
                // Gone while we worked, the copy is valid: "in quarantine"; one outcome in the manifest and the result (S-18).
                return Complete(session, item, QuarantineOutcome.Moved, null, FirewallQuarantineStatus.Quarantined, null);
            }

            var code = Refusal(reads, detail, name, validate)
                ?? (FirewallBackup.Encode(detail.Details!.Data).AsSpan().SequenceEqual(bytes) ? null : "ObjectChanged");
            if (code is not null)
            {
                return Finish(session, item, code, code);
            }
        }
        catch (SystemIoException)
        {
            return Finish(session, item, "CheckFailed", "CheckFailed");
        }

        // 5. The removal — only here (S-12); the platform removes only when exactly one rule carries the name.
        try
        {
            switch (await firewall.RemoveAsync(name, CancellationToken.None).ConfigureAwait(false))
            {
                case FirewallRemoveResult.Ambiguous:
                    return Finish(session, item, "ObjectChanged", "ObjectChanged");
                default:
                    break;
            }
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.FirewallDeleteFailed, e.Kind),
                e.Kind == IoErrorKind.AccessDenied ? "AccessDenied" : "DeleteFailed");
        }

        // 6. The outcome (FR-4): confirmed by reading ALL rules.
        IReadOnlyList<FirewallRuleRead> after;
        try
        {
            after = await firewall.GetRulesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (SystemIoException)
        {
            // Cannot tell: no outcome line — the reconciliation at the next start reads the system and decides (FR-4).
            return new(FirewallQuarantineStatus.Failed, "CheckFailed");
        }

        if (!FirewallLocations.AllNamesKnown(after))
        {
            return new(FirewallQuarantineStatus.Failed, "CheckFailed"); // an entry without a name could be ours: cannot tell
        }

        return IsAbsent(after, name)
            ? Complete(session, item, QuarantineOutcome.Moved, null, FirewallQuarantineStatus.Quarantined, null)
            : Finish(session, item, QuarantineReasons.FirewallStillPresent, "DeleteFailed");
    }

    private static async Task<(IReadOnlyList<FirewallRuleRead> Reads, FirewallRuleDetailsRead Detail)> ReadAsync(IFirewall firewall, string name)
    {
        // The details first, the pass over ALL rules right after: the pass is the later (and so the stricter) word; a change between
        // the two shows as a difference between them (Refusal compares them).
        var detail = await firewall.GetRuleDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
        var reads = await firewall.GetRulesAsync(CancellationToken.None).ConfigureAwait(false);
        return (reads, detail);
    }

    /// <summary>Provably gone: every entry has a readable name and none is ours (an unnamed entry could be it).</summary>
    private static bool IsAbsent(IReadOnlyList<FirewallRuleRead> reads, string name) =>
        FirewallLocations.AllNamesKnown(reads) && !reads.Any(r => FirewallLocations.SameName(r.Name, name));

    /// <summary>Eligibility (FR-1, FR-3, AC-2) and the ownership checks on one read. Null = may go on.</summary>
    internal static string? Refusal(IReadOnlyList<FirewallRuleRead> reads, FirewallRuleDetailsRead detail, string name, Func<IReadOnlyList<FirewallRuleRead>, string?> validate)
    {
        // S-14 on the fresh pass over ALL rules: still exactly one, still local, same path/direction/action/profile/state, still bound to the owner.
        if (validate(reads) is { } code)
        {
            return code;
        }

        // The details that are copied and the rule that was checked must say the same (one object, S-14).
        var same = reads.Where(r => FirewallLocations.SameName(r.Name, name)).Take(2).ToList();
        if (detail.Matches != 1 || detail.Details is not { } details || same.Count != 1 || same[0].Definition is not { } checkedRule
            || checkedRule != details.Definition || !Consistent(details.Definition, details.Data) || details.Data.Name != name)
        {
            return "ObjectChanged";
        }

        return FirewallBackup.RestoreRefusal(details.Data, details.Unreadable);
    }

    private static bool Consistent(FirewallRuleDefinition rule, FirewallRuleData data) =>
        rule.Name == data.Name && rule.Description == data.Description && rule.ApplicationName == data.ApplicationName
        && rule.ServiceName == data.ServiceName && rule.Direction == data.Direction && rule.Enabled == data.Enabled
        && rule.Allow == data.Allow && rule.Profiles == data.Profiles && rule.HasPackage == !string.IsNullOrEmpty(data.LocalAppPackageId);

    private static bool Verify(IFileSystem files, string slotPath, FirewallRuleData expected)
    {
        try
        {
            return files.GetQuarantineSource(slotPath) is { IsReparsePoint: false, IsDirectory: false } && FirewallBackup.Matches(files.ReadAllBytes(slotPath), expected);
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    private static FirewallQuarantineResult Finish(QuarantineSession session, QuarantineItemHandle item, string manifestReason, string reason) =>
        Complete(session, item, QuarantineOutcome.Failed, manifestReason, FirewallQuarantineStatus.Failed, reason);

    private static FirewallQuarantineResult Complete(
        QuarantineSession session, QuarantineItemHandle item, QuarantineOutcome outcome, string? manifestReason,
        FirewallQuarantineStatus status, string? reason)
    {
        // A refused Complete: the actual status is reported; the startup reconciliation writes the outcome.
        var failure = session.Complete(item, outcome, manifestReason);
        return new(status, status == FirewallQuarantineStatus.Quarantined ? null : reason, failure is not null);
    }
}
