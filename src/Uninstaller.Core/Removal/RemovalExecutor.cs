using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

public sealed class RemovalExecutor(IFileSystem files, IRegistry registry, ISystemEnvironment environment,
    PathNormalizer normalizer, ISafetyGuard guard, IQuarantineStore quarantine, IJournal journal,
    IEnumerable<IRemovalHandler> handlers, ILogger<RemovalExecutor> log, PendingRebootQuarantine? pending = null) : IRemovalExecutor
{
    private readonly IRemovalHandler[] _handlers = [.. handlers];

    public Task<RemovalSummary> ExecuteAsync(RemovalPlan plan, ForeignInstallIndex? index,
        IProgress<RemovalProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecutePlanAsync(plan, index, progress, cancellationToken));

    private async Task<RemovalSummary> ExecutePlanAsync(RemovalPlan plan, ForeignInstallIndex? index,
        IProgress<RemovalProgress>? progress, CancellationToken token)
    {
        // F-055 FR-2: the permanent mode is accepted only with the one-time consent of exactly this selection and a confirmed reason.
        var permanent = plan.Mode == QuarantineMode.PermanentByUserChoice && plan.Consent is { } consent
            && consent.Matches(plan.Selected) && PermanentDeleteGate.Assess(plan.Selected, consent.Assessment.QuarantineDisabled) == consent.Assessment
            && PermanentDeleteGate.Warrants(plan.Selected, consent.Assessment)
            && consent.TryUse() ? consent : null;
        if ((plan.Mode != QuarantineMode.Quarantine && permanent is null) || plan.Selected.IsDefaultOrEmpty)
        {
            return new([], Totals([]), new Dictionary<RemovalTarget, RemovalTotals>(), false,
                plan.Mode == QuarantineMode.Quarantine ? null : "UnsupportedMode");
        }

        var audit = new RemovalJournal(journal, quarantine, permanent);
        var content = index?.Targets == plan.Targets
            ? new RemovalContent(files, registry, environment, normalizer, guard, index, plan.Selected, log) { Stop = token } : null;
        var items = new RemovalItemResult[plan.Selected.Length];
        var clock = Stopwatch.StartNew();
        var last = TimeSpan.Zero;
        var current = 0;
        var cancelled = false;
        string? failure = null;

        // BUG-049-01: throttled; inside one element-wise finding also the number of its elements done.
        void Report(FindingTarget target, int itemsDone = 0, int itemsTotal = 0)
        {
            if (progress is null || (current != items.Length && clock.Elapsed - last < TimeSpan.FromMilliseconds(50)))
            {
                return;
            }

            try
            {
                progress.Report(new(current, items.Length, target, ItemsDone: itemsDone, ItemsTotal: itemsTotal));
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Removal progress observer failed.");
            }

            last = clock.Elapsed;
        }

        var run = new Run(files, _handlers, audit, content, plan, pending, permanent, log, Report, token);
        try
        {
            var queue = Enumerable.Range(0, items.Length).OrderBy(n => Order(plan.Selected[n].Target))
                .ThenBy(n => EmptyOnlyDepth(plan.Selected[n]) is null ? 0 : 1)
                .ThenByDescending(n => EmptyOnlyDepth(plan.Selected[n]) ?? 0).ToList();
            var services = queue.Count(n => plan.Selected[n].Target is ServiceTarget);
            var tries = new Dictionary<int, int>();
            for (var next = 0; next < queue.Count; next++)
            {
                var i = queue[next];
                var finding = plan.Selected[i];
                if (failure is null && token.IsCancellationRequested)
                {
                    cancelled = true;
                }

                var outcome = failure is not null || cancelled
                    ? new RemovalOutcome(RemovalStatus.NotExecuted, failure ?? "Cancelled")
                    : await run.ItemAsync(finding);
                cancelled |= run.Stopped; // also when the interrupted finding is the last one

                // F-050 FR-3: a service goes after the ones that depend on it. It is refused before any change, so it is simply tried again
                // after the other services of the plan; every service at most as many times as there are services.
                if (!audit.Unavailable && outcome is { Status: RemovalStatus.Skipped, ReasonCode: "HasDependents" } && next + 1 < services
                    && (tries[i] = tries.GetValueOrDefault(i) + 1) < services)
                {
                    run.Forget(finding.Target);
                    queue.RemoveAt(next--);
                    queue.Insert(services - 1, i);
                    continue;
                }

                if (!audit.Unavailable && !await audit.ItemAsync(JournalActionKind.RemovalItemResult, finding, finding.Target,
                        (outcome.Status == RemovalStatus.NotExecuted ? null : run.Size) ?? finding.SizeBytes ?? 0, outcome)
                    && outcome.Status is RemovalStatus.AlreadyAbsent or RemovalStatus.Skipped)
                {
                    outcome = JournalFailure;
                }

                if (audit.Unavailable || outcome.StopOperation)
                {
                    failure = audit.Unavailable ? "JournalUnavailable" : "ManifestWriteFailed";
                }

                items[i] = new(finding, outcome.Status, outcome.ReasonCode, outcome.MovedBytes, outcome.Moved, outcome.Remaining, outcome.Detail)
                {
                    Interrupted = outcome.Interrupted,
                    AwaitsReboot = outcome.AwaitsReboot,
                };
                current++;
                Report(finding.Target);
            }
        }
        finally
        {
            await audit.FinishAsync(items.OfType<RemovalItemResult>(), cancelled, failure);
        }

        IReadOnlyDictionary<RemovalTarget, ErasureTotals> erasure = new Dictionary<RemovalTarget, ErasureTotals>();
        if (permanent is { Assessment.QuarantineDisabled: true })
        {
            (erasure, items) = await OwnRunErasure.RunAsync(files, quarantine, audit.Operations, permanent.Identities, items,
                !cancelled && failure is null && !audit.Unavailable, log, token, progress, run.KeptSources);
        }

        var byTarget = items.GroupBy(i => i.Finding.Owner).ToDictionary(g => g.Key, g => Totals(g));
        return new(items, Totals(items), byTarget, cancelled, audit.Unavailable ? "JournalUnavailable" : failure,
            erasure.Values.Sum(e => e.Kept), erasure.Values.Sum(e => e.AfterReboot), erasure.Values.Sum(e => e.ErasedBytes))
        {
            Erasure = erasure,
        };
    }

    /// <summary>P-93: a folder / key that goes only when empty is tried after everything else of its kind, the deepest first; otherwise
    /// an outer one listed before its inner one stays behind empty. Null for every other finding: their order is not changed (a
    /// whole folder must not come after a part of it).</summary>
    private static int? EmptyOnlyDepth(Finding finding) => finding.Contents?.Mode != ContentMode.IfEmpty ? null : finding.Target switch
    {
        FileSystemTarget file => file.Path.Segments.Count,
        RegistryKeyTarget key => key.Key.Segments.Count,
        _ => null,
    };

    internal static int Order(FindingTarget target) => target switch
    {
        ServiceTarget => 0,
        ScheduledTaskTarget => 1,
        FirewallRuleTarget => 2,

        // F-036 FR-4: an association reset goes BEFORE the removal of its ProgID tree (keys, 5).
        AssociationResetTarget => 3,

        // F-031: App Paths "Path" before the default value of its entry (FR-2); a SharedDLLs counter after its file (FR-3).
        RegistryValueTarget v when SharedRegistryLocations.IsAppPathsPath(v.Key, v.ValueName) => 3,
        RegistryValueTarget v when SharedRegistryLocations.Classify(v.Key) == SharedLocation.AppPathsEntry && v.ValueName.Length == 0 => 5,
        RegistryValueTarget v when SharedRegistryLocations.Classify(v.Key) == SharedLocation.SharedDlls => 7,

        // F-034 FR-4: a StartupApproved mark goes after every source (values 4, keys 5, files 6).
        RegistryValueTarget v when StartupLocations.MarkKindOf(v.Key) is not null => 7,
        RegistryValueTarget => 4,
        RegistryKeyTarget => 5,
        FileSystemTarget => 6,
        _ => 8,
    };

    internal static RemovalTotals Totals(IEnumerable<RemovalItemResult> items)
    {
        var counts = Enum.GetValues<RemovalStatus>().ToDictionary(s => s, _ => 0);
        long bytes = 0;
        foreach (var item in items)
        {
            counts[item.Status]++;
            bytes += item.MovedBytes;
        }

        return new(counts, bytes);
    }

    private static RemovalOutcome JournalFailure => new(RemovalStatus.Failed, "JournalUnavailable", StopOperation: true);
    private static RemovalOutcome Skip(string reason) => new(RemovalStatus.Skipped, reason);

    private sealed class Run(IFileSystem fs, IRemovalHandler[] handlers, RemovalJournal audit, RemovalContent? content, RemovalPlan plan,
        PendingRebootQuarantine? pending, PermanentDeleteConsent? consent, ILogger log,
        Action<FindingTarget, int, int> progress, CancellationToken token)
    {
        private static bool Gone(RemovalStatus status) => status is RemovalStatus.Quarantined or RemovalStatus.DeletedPermanently;

        private readonly Dictionary<FindingTarget, RemovalOutcome> _attempts = [];
        private readonly HashSet<FindingTarget> _movedTrees = [];
        private readonly HashSet<FindingTarget> _blocked = plan.Selected.Where(f => !f.IsSelectable).Select(f => f.Target).ToHashSet();
        public long? Size { get; private set; }

        /// <summary>"Stop" interrupted a finding: it was not finished (BUG-049-01).</summary>
        public bool Stopped { get; private set; }

        /// <summary>S-10: folders which changed during their move and stayed in quarantine.</summary>
        public HashSet<string> KeptSources { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The item was refused before any change and will be tried again.</summary>
        public void Forget(FindingTarget target) => _attempts.Remove(target);

        public async Task<RemovalOutcome> ItemAsync(Finding finding)
        {
            Size = null;
            if (content is null)
            {
                return Skip("MissingSafetyData");
            }

            if (!finding.IsSelectable)
            {
                return Skip("NotSelectable");
            }

            if (!plan.Targets.Contains(finding.Owner))
            {
                return Skip("UnknownOwner");
            }

            // F-034 FR-4: a StartupApproved mark only after its source was moved to quarantine in THIS run; otherwise it stays.
            if (finding.Target is RegistryValueTarget mark && StartupLocations.MarkKindOf(mark.Key) is { } kind && !SourceQuarantined(finding, mark, kind))
            {
                return Skip("SourceKept");
            }

            return await AttemptAsync(finding, finding.Target, child: false);
        }

        private bool SourceQuarantined(Finding finding, RegistryValueTarget mark, StartupMarkKind kind)
        {
            var proof = finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.StartupMark && e.Program == finding.Owner.Program && e.Data.ContainsKey(EvidenceDataKeys.SourceLocation));
            if (proof is null)
            {
                return false;
            }

            var location = proof.Data[EvidenceDataKeys.SourceLocation];
            return _attempts.Any(a => Gone(a.Value.Status) && a.Key switch
            {
                FileSystemTarget f => kind == StartupMarkKind.StartupFolder && f.Path.Value.Equals(location, StringComparison.OrdinalIgnoreCase),
                RegistryValueTarget v => kind != StartupMarkKind.StartupFolder && v.Key.Hive == mark.Key.Hive
                    && v.Key.PhysicalSubKey.Equals(location, StringComparison.OrdinalIgnoreCase)
                    && v.ValueName.Equals(mark.ValueName, StringComparison.OrdinalIgnoreCase),
                _ => false,
            });
        }

        private async Task<RemovalOutcome> AttemptAsync(Finding finding, FindingTarget target, bool child,
            FileObjectIdentity? expected = null)
        {
            if (_blocked.Contains(target) || RemovalContent.InsideAny(target, _blocked))
            {
                return Skip("NotSelectable");
            }

            if (_attempts.TryGetValue(target, out var previous))
            {
                return Gone(previous.Status)
                    ? new(RemovalStatus.AlreadyAbsent) : previous with { Moved = 0, MovedBytes = 0 };
            }

            if (RemovalContent.InsideAny(target, _movedTrees))
            {
                return new(RemovalStatus.AlreadyAbsent);
            }

            RemovalOutcome result;
            try
            {
                var handler = handlers.FirstOrDefault(h => h.CanHandle(target));
                if (handler is null)
                {
                    return Skip("UnsupportedKind");
                }

                var inspection = content!.Inspect(finding, target, child, expected);
                if (!child)
                {
                    Size = inspection.Action?.SizeBytes;
                }

                if (!child && finding.Contents?.Mode == ContentMode.ElementWise && !inspection.Children.IsDefault)
                {
                    result = await ChildrenAsync(finding, inspection, handler);
                }
                else if (inspection.Refusal is { } refusal)
                {
                    result = refusal;
                }
                else
                {
                    var action = inspection.Action!;
                    if (action.Kind is QuarantineItemKind.Directory or QuarantineItemKind.RegistryKey
                        && finding.Contents?.Mode == ContentMode.Whole && !child
                        && inspection.Children.Any(t => _attempts.ContainsKey(t) || _blocked.Contains(t)))
                    {
                        return Skip("ObjectChanged");
                    }

                    if (action.TempWhole && KeptInside(finding))
                    {
                        return Skip("ObjectChanged");
                    }

                    result = await ActAsync(action, handler);
                    if (action.TempWhole && CanSplit(result))
                    {
                        result = await TempPartsAsync(finding, action, handler);
                    }

                    if (!child && action.Kind == QuarantineItemKind.Directory && !inspection.Children.IsDefaultOrEmpty
                        && result is { Status: RemovalStatus.Failed, ReasonCode: "Busy" or "AccessDenied", StopOperation: false }
                        && !audit.Unavailable)
                    {
                        result = await ChildrenAsync(finding, inspection, handler);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Stopped = true; // only the walk of a whole folder, before any change
                result = new(RemovalStatus.NotExecuted, "Cancelled");
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.AccessDenied)
            {
                result = new(RemovalStatus.Failed, "AccessDenied");
            }
            catch (Exception e)
            {
                result = CheckFailed(e, target);
            }

            _attempts[target] = result;
            if (Gone(result.Status) && (child || finding.Contents?.Mode != ContentMode.ElementWise)
                && target is FileSystemTarget { IsDirectory: true } or RegistryKeyTarget)
            {
                _movedTrees.Add(target);
            }

            return result;
        }

        /// <summary>BUG-049-03: something inside the folder has to stay - another finding of the run, or one which did not go.</summary>
        private bool KeptInside(Finding finding)
        {
            bool Inside(FindingTarget t) => RemovalContent.Inside(t, finding.Target);
            return _blocked.Any(Inside)
                || plan.Selected.Any(f => Inside(f.Target) && (f.Owner != finding.Owner || f.Group == FindingGroup.Saves))
                || _attempts.Any(a => Inside(a.Key) && !Gone(a.Value.Status) && a.Value.Status != RemovalStatus.AlreadyAbsent);
        }

        private bool CanSplit(RemovalOutcome result) =>
            result is { Status: RemovalStatus.Failed, ReasonCode: "Busy" or "AccessDenied", StopOperation: false } && !audit.Unavailable;

        /// <summary>BUG-049-03: something inside a folder of %TEMP% is in use. Its subfolders and files are moved one by one, a
        /// subfolder which cannot go is split the same way; a folder itself goes only when nothing is left in it.</summary>
        private async Task<RemovalOutcome> TempPartsAsync(Finding finding, RemovalAction whole, IRemovalHandler handler)
        {
            var root = (FileSystemTarget)whole.Target;
            var total = whole.Elements; // inside the folder, as counted right before; the numbers below are elements (BUG-049-01)
            var moved = 0;
            var remaining = 0;
            var waiting = 0;
            long bytes = 0;
            var stopOperation = false;
            RemovalOutcome? problem = null;
            bool Halted() => stopOperation || audit.Unavailable || Stopped || (Stopped = token.IsCancellationRequested);

            // Elements: what goes with this part when it goes.
            async Task<(RemovalOutcome Outcome, int Elements)> Part(FileSystemTarget target, bool emptied)
            {
                try
                {
                    var inspection = content!.TempPart(finding, target, emptied);
                    return inspection.Refusal is { } refusal ? (await Refused(target, refusal), 0)
                        : (await ActAsync(inspection.Action!, handler), inspection.Action!.Elements + 1);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Stopped = true;
                    return (new(RemovalStatus.NotExecuted, "Cancelled"), 0);
                }
                catch (Exception e)
                {
                    return (await Refused(target, CheckFailed(e, target)), 0);
                }
            }

            // S-18: a part refused before its move is recorded too, as in ChildrenAsync.
            async Task<RemovalOutcome> Refused(FindingTarget target, RemovalOutcome outcome)
            {
                if (outcome.Status is RemovalStatus.Failed or RemovalStatus.Skipped && !audit.Unavailable)
                {
                    await audit.ItemAsync(JournalActionKind.RemovalActionResult, finding, target, 0, outcome);
                }

                return outcome;
            }

            void Count(FindingTarget target, RemovalOutcome outcome, int elements = 0)
            {
                stopOperation |= outcome.StopOperation;
                moved += Gone(outcome.Status) ? elements : 0;
                bytes += outcome.MovedBytes;
                if (Gone(outcome.Status))
                {
                    _attempts[target] = outcome;
                    _movedTrees.Add(target);
                }
                else if (outcome.Status == RemovalStatus.PendingReboot)
                {
                    waiting++;
                }
                else if (outcome.Status is RemovalStatus.Failed or RemovalStatus.Skipped)
                {
                    remaining++;
                    problem ??= outcome;
                }
            }

            async Task Contents(FileSystemTarget folder)
            {
                IReadOnlyList<FileSystemEntry> children;
                try
                {
                    children = fs.ListQuarantineSource(folder.Path.Value);
                }
                catch (Exception e)
                {
                    Count(folder, await Refused(folder, CheckFailed(e, folder)));
                    return;
                }

                foreach (var child in children)
                {
                    if (Halted())
                    {
                        return;
                    }

                    if (content!.Normalize(child.Path) is not { } path)
                    {
                        Count(folder, await Refused(folder, Skip("CheckFailed")));
                        continue;
                    }

                    var target = new FileSystemTarget(path, child.IsDirectory);
                    var (outcome, elements) = await Part(target, emptied: false);
                    if (child is { IsDirectory: true, IsReparsePoint: false } && CanSplit(outcome))
                    {
                        var left = remaining + waiting;
                        await Contents(target);
                        if (left != remaining + waiting || Halted())
                        {
                            continue; // what stays inside is counted already; the folder stays with it
                        }

                        (outcome, elements) = await Part(target, emptied: true);
                    }

                    Count(target, outcome, elements);
                    progress(finding.Target, Math.Min(moved, total), total);
                }
            }

            await Contents(root);
            if (!Halted() && remaining + waiting == 0)
            {
                var (outcome, elements) = await Part(root, emptied: true);
                Count(root, outcome, elements);
            }

            if (Stopped)
            {
                var left = Math.Max(1, Math.Max(remaining + waiting, total - moved));
                var outcome = moved > 0 || waiting > 0 ? new RemovalOutcome(RemovalStatus.Failed, RemovalItemResult.StoppedPartly, bytes, moved, left)
                    : problem ?? new(RemovalStatus.NotExecuted, "Cancelled");
                return outcome with { Interrupted = true, AwaitsReboot = waiting > 0, StopOperation = stopOperation };
            }

            if (remaining == 0 && !stopOperation && !audit.Unavailable)
            {
                return waiting > 0 ? new(RemovalStatus.PendingReboot, MovedBytes: bytes, Moved: moved, Remaining: waiting)
                    : new(RemovalStatus.Quarantined, MovedBytes: bytes, Moved: moved);
            }

            return moved == 0 && problem is not null ? problem with { StopOperation = stopOperation }
                : new(RemovalStatus.Failed, "Partial", bytes, moved, Math.Max(1, remaining), stopOperation);
        }

        private async Task<RemovalOutcome> ChildrenAsync(Finding finding, Inspection inspection, IRemovalHandler handler)
        {
            var processed = 0;
            RemovalOutcome? changed = null; // S-10: a subfolder which stayed in quarantine with something new in it
            var moved = 0;
            var remaining = 0;
            long bytes = 0;
            var waiting = 0;
            RemovalOutcome? problem = null;
            var excluded = finding.Contents!.Excluded.Select(e => e.Target).ToHashSet();
            var eligible = inspection.Children.Where(c => RemovalContent.Inside(c, finding.Target)
                && !excluded.Contains(c) && !RemovalContent.InsideAny(c, excluded)).ToList();

            // BUG-049-01: "Stop" is honoured only here, between two elements - never in the middle of a move and its records.
            RemovalOutcome Interrupted(int untouched)
            {
                Stopped = true;
                var left = Math.Max(1, remaining + waiting + untouched);
                var outcome = moved > 0 || waiting > 0 ? new RemovalOutcome(RemovalStatus.Failed, RemovalItemResult.StoppedPartly, bytes, moved, left)
                    : problem is not null ? problem with { Remaining = left } // attempts were made: their reason is not lost
                    : new(RemovalStatus.NotExecuted, "Cancelled");
                return outcome with
                {
                    Status = changed?.Status ?? outcome.Status,
                    ReasonCode = changed?.ReasonCode ?? outcome.ReasonCode,
                    Interrupted = true,
                    AwaitsReboot = waiting > 0,
                };
            }

            var shown = 0; // never runs back when a checked subfolder does not go after all
            void Show(int done) => progress(finding.Target, shown = Math.Max(shown, done), eligible.Count);

            // BUG-049-02: subfolders which lose everything go with one move each.
            var whole = WholeSubfolders.Of(finding, eligible,
                [.. excluded, .. inspection.Children.Except(eligible), .. _blocked, .. _attempts.Keys,
                    .. plan.Selected.Where(f => !ReferenceEquals(f, finding)).Select(f => f.Target)]);
            var gone = new HashSet<FindingTarget>();

            foreach (var child in eligible)
            {
                if (gone.Contains(child))
                {
                    continue;
                }

                if (token.IsCancellationRequested)
                {
                    return Interrupted(eligible.Count - processed);
                }

                while (whole?.Next(child) is { } folder)
                {
                    SubtreeInspection subtree;
                    try
                    {
                        subtree = content!.InspectSubtree(finding, folder, whole.Planned, whole.Inside(folder), Consented,
                            done => Show(processed + done), !whole.ReadsAfresh(folder));
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return Interrupted(eligible.Count - processed);
                    }
                    catch (Exception e)
                    {
                        CheckFailed(e, folder);
                        whole.CheckRefused(folder, [folder]);
                        continue;
                    }

                    if (subtree.Action is not { } action)
                    {
                        whole.CheckRefused(folder, subtree.Refused);
                        continue;
                    }

                    var one = await ActAsync(action, handler);
                    var kept = one.ReasonCode == RemovalItemResult.ChangedDuringMove;
                    if (kept)
                    {
                        changed ??= one;
                        remaining++;
                        problem ??= one;
                    }

                    if (Gone(one.Status) || kept)
                    {
                        var elements = whole.Elements(folder);
                        foreach (var element in elements)
                        {
                            gone.Add(element);
                            _attempts[element] = one;
                        }

                        _movedTrees.Add(folder);
                        processed += elements.Count;
                        moved += elements.Count;
                        bytes += one.MovedBytes;
                    }
                    else
                    {
                        // The folder is judged again on its own later, as if it was never tried.
                        _attemptedAction.Remove(folder);
                        whole.MoveFailed(folder);
                    }

                    if (one.StopOperation || audit.Unavailable)
                    {
                        return new(RemovalStatus.Failed, changed?.ReasonCode ?? (moved > 0 ? "Partial" : one.ReasonCode), bytes, moved, remaining, true);
                    }

                    Show(processed);
                    if (token.IsCancellationRequested && processed < eligible.Count)
                    {
                        return Interrupted(eligible.Count - processed);
                    }

                    if (gone.Contains(child))
                    {
                        break;
                    }
                }

                if (gone.Contains(child))
                {
                    continue;
                }

                var id = child is FileSystemTarget file ? inspection.Identities?.GetValueOrDefault(file.Path.Value) : null;
                var outcome = await AttemptAsync(finding, child, true, id);
                moved += outcome.Moved;
                bytes += outcome.MovedBytes;
                if (outcome.Status == RemovalStatus.PendingReboot)
                {
                    waiting++;
                }

                if (outcome.Status is RemovalStatus.Failed or RemovalStatus.Skipped)
                {
                    if (outcome.ReasonCode != "NotEmpty")
                    {
                        remaining++;
                        problem ??= outcome;
                    }

                    if (!audit.Unavailable && !_attemptedAction.Contains(child))
                    {
                        await audit.ItemAsync(JournalActionKind.RemovalActionResult, finding, child, 0, outcome);
                    }
                }

                if (outcome.StopOperation || audit.Unavailable)
                {
                    return new(RemovalStatus.Failed, moved > 0 ? "Partial" : outcome.ReasonCode, bytes, moved, remaining, true);
                }

                Show(++processed);
            }

            if (token.IsCancellationRequested && problem is null && inspection.Action is not null)
            {
                return Interrupted(0); // the folder itself has not gone yet
            }

            var parent = inspection.Refusal ?? Skip("NotEmpty");
            if (problem is null && inspection.Action is { } root)
            {
                try
                {
                    var empty = content!.Inspect(finding, finding.Target, child: true, root.Identity);
                    parent = empty.Refusal ?? await ActAsync(empty.Action!, handler);
                }
                catch (Exception e)
                {
                    parent = CheckFailed(e, finding.Target);
                }
            }

            // F-053: files waiting for the reboot keep their folder in place; nothing else went wrong. Remaining = the waiting files.
            if (waiting > 0 && problem is null && parent.Status != RemovalStatus.Failed)
            {
                return new(RemovalStatus.PendingReboot, MovedBytes: bytes, Moved: moved, Remaining: waiting, StopOperation: parent.StopOperation);
            }

            // An ElementWise container may stay by design. A Whole fallback must account for its root too.
            var incomplete = finding.Contents!.Mode == ContentMode.Whole && parent.Status == RemovalStatus.Skipped;
            if (problem is not null || parent.Status == RemovalStatus.Failed || incomplete)
            {
                var error = problem ?? parent;
                return moved == 0 ? error
                    : new(RemovalStatus.Failed, changed?.ReasonCode ?? "Partial", bytes, moved, Math.Max(1, remaining), error.StopOperation);
            }

            return moved == 0 ? parent : new(RemovalStatus.Quarantined, MovedBytes: bytes,
                Moved: moved + parent.Moved, StopOperation: parent.StopOperation);
        }

        /// <summary>S1-1: with the quarantine switched off (P-77) another object at the path of a top-level file or link than the one
        /// recorded in the consent is skipped. Nothing is deleted here: everything is moved and erased by <see cref="OwnRunErasure"/>.</summary>
        private RemovalOutcome? ConsentGate(RemovalAction action) =>
            consent is not null && action.Target == action.Finding.Target && action.Target is FileSystemTarget { IsDirectory: false } file
                && action.Kind is QuarantineItemKind.File or QuarantineItemKind.Link
                && consent.Identities.TryGetValue(file.Path.Value, out var seen) && action.Identity != seen
                    ? Skip("ObjectChanged") : null;

        /// <summary>P-77: with the quarantine switched off a folder goes whole only if the consent recorded every object in it — one
        /// other object would keep the whole of it from being erased, not only itself.</summary>
        private bool Consented(string path, FileObjectIdentity now) => consent is not { Assessment.QuarantineDisabled: true }
            || (consent.Identities.TryGetValue(path, out var seen)
                && now.VolumeSerialNumber == seen.VolumeSerialNumber && now.FileId == seen.FileId);

        /// <summary>P-77: only the very file recorded in the consent of a switched-off quarantine is marked for erasing after the reboot.</summary>
        private bool ErasedAfterReboot(RemovalAction action) => consent is { Assessment.QuarantineDisabled: true }
            && action.Target is FileSystemTarget file && action.Identity is { } now && consent.Identities.TryGetValue(file.Path.Value, out var seen)
            && now.VolumeSerialNumber == seen.VolumeSerialNumber && now.FileId == seen.FileId;

        private readonly HashSet<FindingTarget> _attemptedAction = [];

        private async Task<RemovalOutcome> ActAsync(RemovalAction action, IRemovalHandler handler)
        {
            var finding = action.Finding;
            var target = action.Target;
            _attemptedAction.Add(target);
            RemovalOutcome result;
            try
            {
                var session = await audit.StartAsync(finding.Owner);
                if (session is null || !await audit.ItemAsync(JournalActionKind.RemovalPlanned, finding, target, action.SizeBytes, null))
                {
                    return JournalFailure;
                }

                result = CheckIdentity(action) ?? ConsentGate(action) ?? await handler.RemoveAsync(action, session);
                if (result.ReasonCode == RemovalItemResult.ChangedDuringMove && target is FileSystemTarget stuck)
                {
                    KeptSources.Add(stuck.Path.Value); // never erased by this run
                }

                if (content!.TakeValidationStopped() && !Gone(result.Status))
                {
                    Stopped = true; // "Stop" during the last look: nothing was moved
                    result = new(RemovalStatus.NotExecuted, "Cancelled", StopOperation: result.StopOperation);
                }

                if (pending is not null && result is { Status: RemovalStatus.Failed, ReasonCode: "Busy", StopOperation: false }
                    && target is FileSystemTarget { IsDirectory: false } && action.Identity is not null && action.Kind == QuarantineItemKind.File)
                {
                    result = await PendingAsync(action, session);
                }
            }
            catch (Exception e)
            {
                log.LogError(e, "Removal: the handler of {Target} failed.", target);
                result = new(RemovalStatus.Failed, "HandlerFailed");
            }

            await audit.ItemAsync(JournalActionKind.RemovalActionResult, finding, target, action.SizeBytes, result);
            return result;
        }

        /// <summary>F-053 FR-1: only a confirmed lock (Busy — an access error is not one). F-049 is repeated on the same file and identity.</summary>
        private async Task<RemovalOutcome> PendingAsync(RemovalAction action, QuarantineSession session)
        {
            try
            {
                var again = action is { TempWhole: true, Target: FileSystemTarget file }
                    ? content!.TempPart(action.Finding, file, expected: action.Identity) : content!.Inspect(action.Finding, action.Target, child: true, action.Identity);
                if (again.Refusal is { } refusal)
                {
                    return refusal;
                }

                var outcome = await pending!.TryScheduleAsync(again.Action!, session, eraseAfterReboot: ErasedAfterReboot(again.Action!));

                // R1-6: the stage "requested" gets its own journal record (how the call ended, what the queue showed).
                if (outcome.Detail is not null)
                {
                    await audit.ItemAsync(JournalActionKind.PendingRebootMove, action.Finding, action.Target, action.SizeBytes, outcome);
                    outcome = outcome with { Detail = null };
                }

                return outcome;
            }
            catch (Exception e)
            {
                return CheckFailed(e, action.Target);
            }
        }

        /// <summary>Any doubt = the object stays (S-14); the reason goes to the diagnostic log.</summary>
        private RemovalOutcome CheckFailed(Exception e, FindingTarget target)
        {
            log.LogWarning(e, "Removal: {Target} cannot be checked; it stays.", target);
            return Skip("CheckFailed");
        }

        private RemovalOutcome? CheckIdentity(RemovalAction action)
        {
            try
            {
                return action.Target is FileSystemTarget file && fs.GetQuarantineSourceIdentity(file.Path.Value) != action.Identity
                    ? Skip("ObjectChanged") : null;
            }
            catch (Exception e)
            {
                return CheckFailed(e, action.Target);
            }
        }
    }
}
