using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

public enum FirewallQuarantineStatus
{
    /// <summary>The copy is verified and the rules are gone.</summary>
    Quarantined,

    /// <summary>The rule does not exist (nothing was written).</summary>
    Absent,

    /// <summary>Refused before the first write; <see cref="FirewallQuarantineResult.Reason"/> is the code.</summary>
    Refused,

    /// <summary>Not removed (the outcome Failed is in the manifest unless <see cref="FirewallQuarantineResult.StopOperation"/>).</summary>
    Failed,

    /// <summary>P-105: only some rules of the name are gone; the copy of all of them stays restorable.</summary>
    PartiallyRemoved,
}

/// <param name="StopOperation">The manifest could not be written: the whole operation stops.</param>
public sealed record FirewallQuarantineResult(FirewallQuarantineStatus Status, string? Reason = null, bool StopOperation = false);

/// <summary>
/// F-052 (like <c>TaskQuarantine</c>): the rules of one name into the quarantine — pass over ALL rules and details → eligibility and
/// ownership checks → Planned → copy of EVERY rule in firewall\&lt;n&gt;.json written and read back → read again (byte-equal to the copy,
/// checks again) → remove → pass → outcome. Everything before Planned only reads. THE ONLY caller of IFirewall.RemoveAsync
/// (architecture test): it runs only after a flushed Planned and a verified copy (S-12, S-14) and only while EVERY rule that carries
/// the name is one of the copy (P-105: the system does not say which one a removal takes). The mode of the operation is never looked at
/// (FR-2: no copy, no change, also in the F-055 mode). Never a group of rules, never a profile or a general setting.
/// Once started, the item runs to its outcome.
/// </summary>
internal static class FirewallQuarantine
{
    /// <param name="validate">The ownership checks on a FRESH pass over all rules (S-03, S-05, S-06, S-14); null = still ours, else the reason code.</param>
    public static async Task<FirewallQuarantineResult> RunAsync(
        QuarantineSession session, IFirewall firewall, IFileSystem files, string name, Func<IReadOnlyList<FirewallRuleRead>, string?> validate)
    {
        // 1. Read and check (FR-1, FR-3): reads only.
        FirewallRuleData[] copy;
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

            copy = [.. detail.Rules.Select(r => r.Data)];
        }
        catch (SystemIoException e)
        {
            return e.Kind == IoErrorKind.AccessDenied
                ? new(FirewallQuarantineStatus.Failed, "AccessDenied")
                : new(FirewallQuarantineStatus.Refused, "CheckFailed");
        }

        // 2. Planned (FR-2), flushed, on the system volume; the copy in memory.
        var bytes = FirewallBackup.EncodeAll(copy);
        var data = new Dictionary<string, string>
        {
            ["schema"] = Text(copy.Length == 1 ? FirewallBackup.Schema : FirewallBackup.GroupSchema),
        };
        if (copy.Length > 1)
        {
            data["rules"] = Text(copy.Length); // shown in the list only
        }

        var plan = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.FirewallRule, copy[0].Name, QuarantineSlotKind.Firewall, bytes.Length)
        {
            Data = data,
        });
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            return failure.Kind == QuarantineFailureKind.ManifestWriteFailed
                ? new(FirewallQuarantineStatus.Failed, "ManifestWriteFailed", StopOperation: true)
                : new(FirewallQuarantineStatus.Failed, "QuarantineUnavailable");
        }

        // 3. The slot, then read back and compare (FR-2): no reliable copy — no rule is touched.
        try
        {
            files.WriteAllBytesAtomic(item.SlotPath!, bytes);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.FirewallBackupWriteFailed, e.Kind), "BackupFailed");
        }

        if (!Verify(files, item.SlotPath!, copy))
        {
            return Finish(session, item, QuarantineReasons.FirewallBackupVerificationFailed, "BackupFailed");
        }

        // 4. The same checks again right before the removal (FR-1, FR-3): the objects must be exactly the copied ones.
        try
        {
            var (reads, detail) = await ReadAsync(firewall, name).ConfigureAwait(false);
            if (IsAbsent(reads, name))
            {
                // Gone while we worked, the copy is valid: "in quarantine"; one outcome in the manifest and the result (S-18).
                return Removed(session, item);
            }

            var code = Refusal(reads, detail, name, validate)
                ?? (FirewallBackup.EncodeAll([.. detail.Rules.Select(r => r.Data)]).AsSpan().SequenceEqual(bytes) ? null : "ObjectChanged");
            if (code is not null)
            {
                return Finish(session, item, code, code);
            }
        }
        catch (SystemIoException)
        {
            return Finish(session, item, "CheckFailed", "CheckFailed");
        }

        // 5. The removal — only here (S-12), one call per rule at most. After each one ALL rules are read again (FR-4); the next call
        // only when what is left under the name is a part of the copy and nothing else.
        var left = copy.Length;
        for (var call = 0; call < copy.Length; call++)
        {
            string? failedReason = null;
            string? failedCode = null;
            try
            {
                if (await firewall.RemoveAsync(name, left, CancellationToken.None).ConfigureAwait(false) == FirewallRemoveResult.Ambiguous)
                {
                    (failedReason, failedCode) = ("ObjectChanged", "ObjectChanged");
                }
            }
            catch (SystemIoException e)
            {
                failedReason = QuarantineReasons.WithKind(QuarantineReasons.FirewallDeleteFailed, e.Kind);
                failedCode = e.Kind == IoErrorKind.AccessDenied ? "AccessDenied" : "DeleteFailed";
            }

            // A single rule that was refused or failed: nothing to read, nothing could be partial.
            if (failedReason is not null && copy.Length == 1)
            {
                return Finish(session, item, failedReason, failedCode!);
            }

            IReadOnlyList<FirewallRuleData> missing;
            bool foreign;
            bool allLocal;
            int present;
            try
            {
                var reads = await firewall.GetRulesAsync(CancellationToken.None).ConfigureAwait(false);
                if (!FirewallLocations.AllNamesKnown(reads))
                {
                    return new(FirewallQuarantineStatus.Failed, "CheckFailed"); // an entry without a name could be ours: cannot tell
                }

                if (IsAbsent(reads, name))
                {
                    return Removed(session, item);
                }

                if (copy.Length == 1)
                {
                    return Finish(session, item, QuarantineReasons.FirewallStillPresent, "DeleteFailed");
                }

                var now = await firewall.GetRuleDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
                // "Gone" is judged by the bytes of EVERY rule of the name, whatever its source: the source is told by name, for all
                // rules of it at once (FirewallSources), so it proves nothing about which rule is there. A rule that cannot be read in
                // full, or of unknown source (a store cannot be read), is not "gone" either: cannot tell, no outcome.
                if (now.Matches != now.Rules.Count
                    || now.Rules.Any(r => r.Unreadable.Count > 0 || r.Definition.Source == FirewallRuleSource.Unknown))
                {
                    return new(FirewallQuarantineStatus.Failed, "CheckFailed");
                }

                missing = FirewallBackup.Missing(copy, now.Rules.Select(r => r.Data), out foreign);
                allLocal = now.Rules.All(r => r.Definition.Source == FirewallRuleSource.Local);
                present = now.Matches;
            }
            catch (SystemIoException)
            {
                // Cannot tell: no outcome line — the reconciliation at the next start reads the system and decides (FR-4).
                return new(FirewallQuarantineStatus.Failed, "CheckFailed");
            }

            // A rule still carries the name, so "everything is in quarantine" is never said here. A policy rule may be equal to
            // one of ours and hide that it is gone: with one present the item is "partly removed" (its copy is kept).
            var gone = missing.Count > 0 || !allLocal;
            if (failedReason is null && !foreign && allLocal && present < left)
            {
                left = present;
                continue;
            }

            if (gone)
            {
                return Partial(session, item);
            }

            return failedReason is not null
                ? Finish(session, item, failedReason, failedCode!)
                : foreign
                    ? Finish(session, item, "ObjectChanged", "ObjectChanged")
                    : Finish(session, item, QuarantineReasons.FirewallStillPresent, "DeleteFailed");
        }

        return Partial(session, item); // unreachable while every call removes something: never reported as done
    }

    private static string Text(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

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
        // S-14 on the fresh pass over ALL rules: still the same set, all local, same path/direction/action/profile/state, still bound.
        if (validate(reads) is { } code)
        {
            return code;
        }

        // The details that are copied and the rules that were checked must say the same (the same objects, S-14).
        var same = reads.Where(r => FirewallLocations.SameName(r.Name, name)).ToList();
        if (same.Count == 0 || same.Count > FirewallRuleDetailsRead.MaxRulesPerName
            || detail.Matches != same.Count || detail.Rules.Count != same.Count)
        {
            return "ObjectChanged";
        }

        var unpaired = same.Select(r => r.Definition).ToList();
        foreach (var details in detail.Rules)
        {
            if (!unpaired.Remove(details.Definition) || !Consistent(details.Definition, details.Data) || details.Data.Name != name)
            {
                return "ObjectChanged";
            }
        }

        return detail.Rules.Select(r => FirewallBackup.RestoreRefusal(r.Data, r.Unreadable)).FirstOrDefault(r => r is not null);
    }

    private static bool Consistent(FirewallRuleDefinition rule, FirewallRuleData data) =>
        rule.Name == data.Name && rule.Description == data.Description && rule.ApplicationName == data.ApplicationName
        && rule.ServiceName == data.ServiceName && rule.Direction == data.Direction && rule.Enabled == data.Enabled
        && rule.Allow == data.Allow && rule.Profiles == data.Profiles && rule.HasPackage == !string.IsNullOrEmpty(data.LocalAppPackageId);

    private static bool Verify(IFileSystem files, string slotPath, IReadOnlyList<FirewallRuleData> expected)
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

    private static FirewallQuarantineResult Removed(QuarantineSession session, QuarantineItemHandle item) =>
        Complete(session, item, QuarantineOutcome.Moved, null, FirewallQuarantineStatus.Quarantined, null);

    private static FirewallQuarantineResult Partial(QuarantineSession session, QuarantineItemHandle item) =>
        Complete(session, item, QuarantineOutcome.PartiallyDeleted, QuarantineReasons.FirewallPartiallyRemoved,
            FirewallQuarantineStatus.PartiallyRemoved, QuarantineReasons.FirewallPartiallyRemoved);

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
