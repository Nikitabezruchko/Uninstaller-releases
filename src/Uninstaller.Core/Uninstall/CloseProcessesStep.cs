using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Uninstall;

public enum ProcessAnswer { Cancel, ContinueWithoutClosing, CloseListed }

public sealed record CloseProcessesQuestion(ImmutableArray<ProcessInstance> Processes)
    : UninstallQuestion<ProcessAnswer>(ProcessAnswer.Cancel);

public sealed record ProcessesRemainingQuestion(ImmutableArray<ProcessInstance> Processes)
    : UninstallQuestion<ProcessAnswer>(ProcessAnswer.Cancel);

public sealed class CloseProcessesStep(IProcessManager manager, ISettingsStore settings, IFileSystem files, ISafetyGuard guard,
    ICatalogRefresh catalog, IAnchorService anchors, IJournal journal, ILogger<CloseProcessesStep> log) : IUninstallStep
{
    private readonly WorkflowJournal _journal = new(journal, log);
    public const string StepId = "closeProcesses";

    /// <summary>BUG-047-01: the instance ended without (or before) our request — the goal is reached.</summary>
    private const string AlreadyExited = "AlreadyExited";

    /// <summary>Children of a program (Chromium) end shortly after its main process.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    public string Id => StepId;

    public async Task<StepOutcome> RunAsync(UninstallStepContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!settings.Current.CloseProcesses || context.IsSystemComponent)
        {
            return StepOutcome.Skipped;
        }

        var snapshot = await manager.ListAsync(ct).ConfigureAwait(false);
        var candidates = new List<ProcessInstance>();
        var conflicts = new OwnershipResolver(context.Index, context.Targets.Additional);
        var skipped = new Dictionary<string, int>();
        if (snapshot.Inaccessible > 0)
        {
            skipped["Unavailable"] = snapshot.Inaccessible;
        }

        foreach (var process in snapshot.Processes)
        {
            ct.ThrowIfCancellationRequested();
            var reason = process.Pid <= 0 || process.Pid == snapshot.CurrentPid || process.StartTimeUtcTicks <= 0
                || process.Session <= 0 || process.Session != snapshot.Session || string.IsNullOrWhiteSpace(process.Sid)
                || process.Sid != snapshot.Sid ? "DifferentAccountOrSession" : Reject(process, context.Index, conflicts);
            if (reason is null)
            {
                candidates.Add(process);
            }
            else
            {
                skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
            }
        }

        foreach (var (reason, count) in skipped)
        {
            await RecordAsync(context, JournalResult.Skipped, reason, count).ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return StepOutcome.Skipped;
        }

        var answer = await context.AskAsync(new CloseProcessesQuestion([.. candidates]), ct).ConfigureAwait(false);
        if (answer != ProcessAnswer.CloseListed)
        {
            return await DecisionAsync(context, answer, candidates.Count, ct).ConfigureAwait(false);
        }

        var remaining = new List<ProcessInstance>();
        foreach (var process in candidates)
        {
            ct.ThrowIfCancellationRequested();
            string reason;
            try
            {
                // An ended process needs no fresh catalog and no request; one that fails may have ended meanwhile.
                reason = await manager.HasExitedAsync(process, TimeSpan.Zero, ct).ConfigureAwait(false)
                    ? AlreadyExited
                    : await TryCloseAsync(context, process, ct).ConfigureAwait(false);
                if (reason is not (AlreadyExited or nameof(CloseResult.Closed))
                    && await manager.HasExitedAsync(process, TimeSpan.Zero, ct).ConfigureAwait(false))
                {
                    reason = AlreadyExited;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Unable to verify or close process {Pid}.", process.Pid);
                reason = "VerificationFailed";
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                await RecordAsync(context, JournalResult.Cancelled, "Cancelled", 1, process).ConfigureAwait(false);
                throw new OperationCanceledException(ct);
            }

            var closed = reason is nameof(CloseResult.Closed) or AlreadyExited;
            await RecordAsync(context, closed ? JournalResult.Ok : JournalResult.Skipped, reason, 1, process).ConfigureAwait(false);
            if (!closed)
            {
                remaining.Add(process);
            }
        }

        // Before asking: one listed earlier (no window) may have ended after the main process was closed.
        var grace = remaining.Count < candidates.Count ? ExitGrace : TimeSpan.Zero; // one deadline for all of them
        var waited = Stopwatch.StartNew();
        foreach (var process in remaining.ToList())
        {
            var left = grace - waited.Elapsed;
            if (await manager.HasExitedAsync(process, left > TimeSpan.Zero ? left : TimeSpan.Zero, ct).ConfigureAwait(false))
            {
                remaining.Remove(process);
                await RecordAsync(context, JournalResult.Ok, AlreadyExited, 1, process).ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (remaining.Count == 0)
        {
            return StepOutcome.Continue;
        }

        var decision = await context.AskAsync(new ProcessesRemainingQuestion([.. remaining]), ct).ConfigureAwait(false);
        return await DecisionAsync(context, decision, remaining.Count, ct).ConfigureAwait(false);
    }

    private async Task<string> TryCloseAsync(UninstallStepContext context, ProcessInstance process, CancellationToken ct)
    {
        var fresh = await catalog.RefreshAsync(ct).ConfigureAwait(false);
        if (fresh.Find(context.Program.Id) is null)
        {
            return "TargetMissing";
        }

        var targets = await anchors.CaptureTargetsAsync(fresh, context.Program.Id, [], ct).ConfigureAwait(false);
        if (targets.Primary.Anchors.Traits.HasFlag(ProgramTraits.NoLeftoverSearch))
        {
            return "SystemComponent";
        }

        var index = await anchors.BuildIndexAsync(fresh, targets, ct).ConfigureAwait(false);
        var rejected = Reject(process, index, new OwnershipResolver(index, []));
        if (rejected is not null)
        {
            return rejected;
        }

        ct.ThrowIfCancellationRequested();
        return (await manager.CloseAsync(process, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)).ToString();
    }

    private string? Reject(ProcessInstance process, ForeignInstallIndex index, OwnershipResolver conflicts)
    {
        // Only an executable of the target may ever be closed, so anything with another file name and outside its install folder is
        // out at once: judging every process of the machine by all the rules took most of a minute.
        var name = Path.GetFileName(process.Path);
        var installRoots = index.GetTargetRoots(index.Targets.Primary)
            .Where(r => r.Trust == RootTrust.Full && AnchorService.IsInstallRoot(r.Root)).Select(r => r.Root.Path).ToList();
        if (!index.GetTargetExecutables(index.Targets.Primary).Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            && !installRoots.Any(root => process.Path.StartsWith(root.Value + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            return "UnconfirmedExecutable";
        }

        var verdict = guard.Evaluate(new TargetRequest.File(process.Path, PathInputKind.Literal, false), new SafetyContext { Index = index });
        if (!verdict.IsAllowed || verdict.Target is not FileSystemTarget file || verdict.TargetLink != TargetLinkKind.None)
        {
            return verdict.Rule?.ToCode() ?? "UnsafePath";
        }

        var primary = index.Targets.Primary;
        if (!file.Path.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !(installRoots.Any(file.Path.IsDescendantOf) // BUG-027-01: a helper of the program that no record names
                || (index.GetTargetExecutables(primary).Contains(file.Path)
                    && index.GetTargetRoots(primary).Any(r => r.Trust == RootTrust.Full && file.Path.IsDescendantOf(r.Root.Path)))))
        {
            return "UnconfirmedExecutable";
        }

        if (!conflicts.FindConflicts(file, Confidence.High, [file.Path]).IsEmpty)
        {
            return "S-06";
        }

        try
        {
            return files.GetEntry(file.Path.Value) is { IsDirectory: false, IsReparsePoint: false } ? null : "Unavailable";
        }
        catch (SystemIoException)
        {
            return "Unavailable";
        }
    }

    private async Task<StepOutcome> DecisionAsync(UninstallStepContext context, ProcessAnswer answer, int count, CancellationToken ct)
    {
        var skip = answer == ProcessAnswer.ContinueWithoutClosing && !ct.IsCancellationRequested;
        await RecordAsync(context, skip ? JournalResult.Skipped : JournalResult.Cancelled,
            skip ? "ContinueWithoutClosing" : "Cancelled", count).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return skip ? StepOutcome.Skipped : StepOutcome.Stop("ProcessesCancelled");
    }

    private async Task RecordAsync(UninstallStepContext context, JournalResult result, string reason, int count, ProcessInstance? process = null)
    {
        var data = new Dictionary<string, string> { ["reason"] = reason, ["count"] = count.ToString(CultureInfo.InvariantCulture) };
        if (process is not null)
        {
            data["pid"] = process.Pid.ToString(CultureInfo.InvariantCulture);
        }

        if (!await _journal.WriteAsync(new JournalEntry(JournalActionKind.ProcessClose, result)
        {
            OperationId = context.WorkflowId,
            Program = WorkflowJournal.Describe(context.Program),
            Target = process is null ? null : new JournalTarget(JournalTargetType.FileSystem, process.Path),
            Data = data,
        }).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Cannot record process closure.");
        }
    }
}
