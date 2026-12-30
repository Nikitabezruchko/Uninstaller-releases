using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-028: the leftover search pipeline. S-15 at the entrance; providers in parallel (at most <see cref="ScanOptions.MaxParallelism"/>);
/// EVERY candidate through the guard (fail-closed); merge → attribution → findings → nesting → order. Read-only: it calls nothing
/// but the providers and the guard. Never throws for cancellation (→ Cancelled); returns to the caller before any work (NFR-3).
/// Every scan is independent (no state between calls). Thread-safe.
/// </summary>
public sealed class LeftoverScanner(
    IEnumerable<IFindingProvider> providers,
    ISafetyGuard guard,
    ISettingsStore settings,
    FolderConsolidator consolidator,
    ScanOptions options,
    TimeProvider time,
    ILogger<LeftoverScanner> log) : ILeftoverScanner
{
    private readonly IFindingProvider[] _providers = [.. providers];

    public Task<ScanResult> ScanAsync(ScanRequest request, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Index is not null && !ReferenceEquals(request.Index.Targets, request.Targets))
        {
            // Safety S1-3: S-05 would judge "own" against another target set — refuse before any work.
            throw new ArgumentException("The foreign-install index was built for a different set of removal targets.", nameof(request));
        }

        return Task.Run(() => RunAsync(request, progress, ct), CancellationToken.None);
    }

    private static ScanResult Empty(ScanStatus status, ImmutableArray<RemovalTarget> excluded, bool indexMissing) =>
        new(status, [], [], [], excluded, indexMissing, ScanSummary.Empty);

    private async Task<ScanResult> RunAsync(ScanRequest request, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var total = _providers.Length;
        var completed = 0;
        var found = 0;
        var reporter = new ThrottledProgress(progress, time);
        var stage = ScanStage.Providers;
        ScanProgress Current() => new(total, Volatile.Read(ref completed), stage, Volatile.Read(ref found));
        reporter.Report(Current, force: true);

        var targets = request.Targets;
        var indexMissing = request.Index is null;

        // Every outcome ends with one forced final report (review R1-3): a UI waiting for Completed is never left hanging.
        ScanResult Finish(ScanStatus status, ImmutableArray<RemovalTarget> excludedTargets, bool missing)
        {
            stage = ScanStage.Completed;
            Volatile.Write(ref found, 0);
            reporter.Report(Current, force: true);
            return Empty(status, excludedTargets, missing);
        }

        // S-15: the traits captured with the anchors (never recomputed).
        if (IsSystem(targets.Primary))
        {
            log.LogInformation("Scan: {Program} is a system component or runtime (S-15) — no leftover search.", targets.Primary.Program);
            return Finish(ScanStatus.NotRunSystemComponent, [], indexMissing);
        }

        var excluded = targets.All.Where(IsSystem).ToImmutableArray(); // the primary is not one of them (above)
        foreach (var target in excluded)
        {
            log.LogInformation("Scan: additional target {Program} is a system component (S-15) — excluded from the search.", target.Program);
        }

        if (ct.IsCancellationRequested)
        {
            return Finish(ScanStatus.Cancelled, excluded, indexMissing);
        }

        if (indexMissing)
        {
            log.LogWarning("Scan: no foreign-install index — every path is rejected by S-05 and the result is incomplete.");
        }

        var context = new ScanContext(targets, [.. targets.All.Where(t => !excluded.Contains(t))], request.Index, request.Catalog, settings.Current);
        var safety = context.Safety;
        try
        {
            // 1. Providers.
            var results = new IReadOnlyList<Candidate>?[total];
            var failed = new bool[total];
            // Not disposed on purpose: a provider abandoned on cancellation still releases it later (no wait handle is ever created).
            var gate = new SemaphoreSlim(options.MaxParallelism);
            var tasks = new Task[total];
            for (var i = 0; i < total; i++)
            {
                var slot = i;
                tasks[i] = RunProviderAsync(_providers[slot], context, gate, ct).ContinueWith(
                    t =>
                    {
                        // Faulted is not expected (RunProviderAsync catches everything) but is observed anyway; Canceled = the scan
                        // was cancelled. Late results of an abandoned provider land here and are never read (FR-11).
                        _ = t.Exception;
                        if (t.IsCompletedSuccessfully && !ct.IsCancellationRequested)
                        {
                            results[slot] = t.Result;
                            failed[slot] = t.Result is null;
                            if (t.Result is { } list)
                            {
                                Interlocked.Add(ref found, list.Count);
                            }

                            Interlocked.Increment(ref completed);
                            reporter.Report(Current);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);

            // 2. Guard on every candidate, in (provider, position) order.
            stage = ScanStage.SafetyCheck;
            reporter.Report(Current);
            var candidates = new List<(Candidate Candidate, string ProviderId)>();
            for (var i = 0; i < total; i++)
            {
                if (results[i] is { } list)
                {
                    candidates.AddRange(list.Select(c => (c, _providers[i].Id)));
                }
            }

            var verdicts = new AllowedCandidate?[candidates.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, candidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxParallelism, CancellationToken = ct },
                (i, _) =>
                {
                    verdicts[i] = Check(candidates[i].Candidate, candidates[i].ProviderId, targets, safety, request.Catalog);
                    return ValueTask.CompletedTask;
                }).WaitAsync(ct).ConfigureAwait(false);

            // 3. Result.
            ct.ThrowIfCancellationRequested();
            stage = ScanStage.BuildingResult;
            var allowed = verdicts.Where(v => v is not null).Select(v => v!.Value).ToList();
            ImmutableArray<Finding> findings = [];
            if (request.Index is not { } index)
            {
                // Design decision 7: without the index there is no S-06 either — nothing may be shown, not even registry keys.
                if (allowed.Count > 0)
                {
                    log.LogWarning("Scan: no foreign-install index — {Count} allowed candidate(s) dropped (no cross-check S-06 possible).", allowed.Count);
                }
            }
            else
            {
                Volatile.Write(ref found, allowed.Count);
                reporter.Report(Current);
                var resolver = new OwnershipResolver(index, excluded);
                findings = FindingAssembler.Assemble(allowed, targets, index, resolver, excluded, log);
                ct.ThrowIfCancellationRequested();

                // 4. S-10: the contents of folders and keys (F-082).
                stage = ScanStage.InspectingContents;
                reporter.Report(Current);
                var containers = allowed.Where(a => a.IsContainer).Select(a => a.Target).ToHashSet();
                var input = new ConsolidationInput(guard, safety, index, resolver, containers, options.MaxParallelism);
                findings = await consolidator.ConsolidateAsync(findings, input, ct).WaitAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            var summary = FindingAssembler.Summarize(findings);

            var failedProviders = Enumerable.Range(0, total).Where(i => failed[i]).Select(i => _providers[i]).ToList();
            var uncheckedGroups = failedProviders.SelectMany(p => p.Groups ?? [])
                .Concat(context.PartiallyCheckedGroups.Order()).Distinct().ToImmutableArray();
            var status = failedProviders.Count == 0 && uncheckedGroups.IsEmpty && !indexMissing
                ? ScanStatus.Completed : ScanStatus.Incomplete;
            stage = ScanStage.Completed;
            Volatile.Write(ref found, summary.High + summary.Medium + summary.Low);
            reporter.Report(Current, force: true);
            return new ScanResult(status, findings, uncheckedGroups, [.. failedProviders.Select(p => p.Id)], excluded, indexMissing, summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.LogInformation("Scan: cancelled; no findings are returned (FR-11).");
            return Finish(ScanStatus.Cancelled, excluded, indexMissing);
        }
    }

    private static bool IsSystem(RemovalTarget target) => (target.Anchors.Traits & ProgramTraits.NoLeftoverSearch) != 0;

    /// <summary>One provider on the pool. null = failed (exception, null list or a null candidate, cancellation not requested by us);
    /// the task is Canceled only when the scan is cancelled. Never faults, so an abandoned task never raises UnobservedTaskException.</summary>
    private async Task<IReadOnlyList<Candidate>?> RunProviderAsync(IFindingProvider provider, ScanContext context, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await Task.Run(() => provider.ScanAsync(context, ct), CancellationToken.None).ConfigureAwait(false);
            if (list is null || list.Any(c => c is null))
            {
                log.LogError("Scan: provider {Provider} returned {What}; its candidates are dropped (FR-12).", provider.Id, list is null ? "null" : "a null candidate");
                return null;
            }

            return list;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogError(e, "Scan: provider {Provider} failed; its candidates are dropped (FR-12).", provider.Id);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>FR-6 then the guard (FR-5). Every rejection is logged with the one schema (P-06 safety O-3). null = rejected.</summary>
    private AllowedCandidate? Check(Candidate candidate, string providerId, RemovalTargets targets, SafetyContext safety, CatalogSnapshot catalog)
    {
        var programs = string.Join(",", candidate.Evidence.Select(e => e.Program.Value).Distinct(StringComparer.Ordinal));
        var stranger = candidate.Evidence.FirstOrDefault(e => targets.Find(e.Program) is null);
        if (stranger is not null)
        {
            log.LogWarning(
                "Scan: candidate {Target} of provider {Provider} has evidence of {Program}, which is not a removal target (FR-6); rejected.",
                FindingAssembler.Describe(candidate.Target),
                providerId,
                stranger.Program);
            return null;
        }

        SafetyVerdict verdict;
        try
        {
            verdict = guard.Evaluate(candidate.Target, safety);
            if (verdict is { IsAllowed: true } && candidate.Target is ServiceTarget or ScheduledTaskTarget or FirewallRuleTarget)
            {
                // S-09: the file is kept for another program, so the service, the task or the rule that uses it is kept too.
                verdict = candidate.ReferencedPaths.Select(p => guard.FindSharedUse(p, safety, isRecheck: false)).FirstOrDefault(v => v is not null) ?? verdict;
            }

            // F-082 FR-8: a folder rejected ONLY because roots of other programs lie inside is kept as a container (element-wise).
            // Any other reason (S-03, S-13, S-19, "inside a foreign root") is never rescued; the second call is made only here.
            if (verdict is { IsAllowed: false, Rule: SafetyRuleId.S05, Reason: SafetyReason.ContainsOtherProgramRoot }
                && candidate.Target is FileSystemTarget { IsDirectory: true } folder
                && guard.EvaluateContainer(folder, safety) is { IsAllowed: true } container)
            {
                log.LogInformation(
                    "Scan: {Target} of provider {Provider} contains roots of other programs ({Programs}); kept as a container, element-wise only (F-082 FR-8).",
                    FindingAssembler.Describe(candidate.Target),
                    providerId,
                    string.Join(",", verdict.Programs.Select(id => id.Value)));
                return new AllowedCandidate(candidate, container.Target ?? candidate.Target, providerId, IsContainer: true);
            }
        }
        catch (Exception e)
        {
            // Fail-closed (ADR-003): attributed to the guard's first step, as SafetyGuard itself does for a failure before any rule.
            log.LogError(e, "Scan: the safety guard threw on {Target} of provider {Provider}; rejected.", FindingAssembler.Describe(candidate.Target), providerId);
            log.LogRejection(new SafetyRejection(SafetyRuleId.S19, SafetyStage.Search, FindingAssembler.Describe(candidate.Target), providerId, programs, null));
            return null;
        }

        if (verdict is null || !verdict.IsAllowed)
        {
            var rule = verdict?.Rule ?? SafetyRuleId.S19;
            var owners = verdict is null || verdict.Programs.IsDefaultOrEmpty
                ? null
                : string.Join(",", verdict.Programs.Select(id => catalog.Find(id)?.DisplayName ?? id.Value));
            log.LogRejection(new SafetyRejection(rule, SafetyStage.Search, FindingAssembler.Describe(candidate.Target), providerId, programs, owners));
            return null;
        }

        return new AllowedCandidate(candidate, verdict.Target ?? candidate.Target, providerId);
    }
}
