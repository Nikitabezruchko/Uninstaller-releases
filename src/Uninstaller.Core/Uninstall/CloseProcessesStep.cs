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

namespace Uninstaller.Core.Uninstall;

public enum ProcessAnswer { Cancel, ContinueWithoutClosing, Retry }

/// <param name="Ended">Fires when all the processes have ended by themselves: the question then answers
/// <see cref="ProcessAnswer.Retry"/>, unless the user has answered first.</param>
public sealed record ProcessesRemainingQuestion(ImmutableArray<ProcessInstance> Processes, CancellationToken Ended = default)
    : UninstallQuestion<ProcessAnswer>(ProcessAnswer.Cancel);

public sealed class CloseProcessesStep(IProcessManager manager, IFileSystem files, ISafetyGuard guard,
    ICatalogRefresh catalog, IAnchorService anchors, IJournal journal, ILogger<CloseProcessesStep> log) : IUninstallStep
{
    public const string StepId = "closeProcesses";

    /// <summary>BUG-047-01: the instance ended without (or before) our request — the goal is reached.</summary>
    private const string AlreadyExited = "AlreadyExited";
    private const string Terminated = "Terminated";

    /// <summary>Children of a program (Chromium) end shortly after its main process.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    public string Id => StepId;

    public async Task<StepOutcome> RunAsync(UninstallStepContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (context.IsSystemComponent)
        {
            return StepOutcome.Skipped;
        }

        var snapshot = await manager.ListAsync(ct).ConfigureAwait(false);
        var remaining = new List<ProcessInstance>();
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
                remaining.Add(process);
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

        if (remaining.Count == 0)
        {
            return StepOutcome.Skipped;
        }

        // Keep the original instances across retries. A newly started process is never added.
        while (remaining.Count > 0)
        {
            var before = remaining.Count;
            foreach (var process in remaining.ToArray())
            {
                if (await EndAsync(context, process, ct).ConfigureAwait(false))
                {
                    remaining.Remove(process);
                }
            }

            await DropEndedAsync(context, remaining, remaining.Count < before ? ExitGrace : TimeSpan.Zero, ct).ConfigureAwait(false);
            if (remaining.Count == 0)
            {
                break;
            }

            var answer = await AskWhileRunningAsync(context, remaining, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || answer != ProcessAnswer.Retry)
            {
                return await DecisionAsync(context, answer, remaining.Count, ct).ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();
        return StepOutcome.Continue;
    }

    private async Task<ProcessAnswer> AskWhileRunningAsync(UninstallStepContext context, List<ProcessInstance> remaining, CancellationToken ct)
    {
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var ended = new CancellationTokenSource();
        var answer = context.AskAsync(new ProcessesRemainingQuestion([.. remaining], ended.Token), prompt.Token);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (!answer.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync(prompt.Token).AsTask();
                if (await Task.WhenAny(answer, tick).ConfigureAwait(false) == answer || !await tick.ConfigureAwait(false))
                {
                    break;
                }

                await DropEndedAsync(context, remaining, TimeSpan.Zero, ct).ConfigureAwait(false);
                if (remaining.Count == 0 && !answer.IsCompleted)
                {
                    // The question answers itself; an answer the user gave at the same moment wins (never overwrite a cancel).
                    await ended.CancelAsync().ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // DecisionAsync records the cancellation.
        }
        finally
        {
            if (!answer.IsCompleted)
            {
                await prompt.CancelAsync().ConfigureAwait(false);
            }
        }

        return await answer.ConfigureAwait(false);
    }

    private async Task<bool> EndAsync(UninstallStepContext context, ProcessInstance process, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string reason;
        try
        {
            // An ended process needs no fresh catalog and no request; one that fails may have ended meanwhile.
            reason = await manager.HasExitedAsync(process, TimeSpan.Zero, ct).ConfigureAwait(false)
                ? AlreadyExited
                : await RequestAsync(context, process, ct).ConfigureAwait(false);
            if (reason is not (AlreadyExited or Terminated)
                && await manager.HasExitedAsync(process, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false)) // the request is out: its true outcome is recorded
            {
                reason = AlreadyExited;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Unable to verify or end process {Pid}.", process.Pid);
            reason = "VerificationFailed";
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            await RecordAsync(context, JournalResult.Cancelled, "Cancelled", 1, process).ConfigureAwait(false);
            throw new OperationCanceledException(ct);
        }

        var ended = reason is Terminated or AlreadyExited;
        await RecordAsync(context, ended ? JournalResult.Ok : JournalResult.Skipped, reason, 1, process).ConfigureAwait(false);
        return ended;
    }

    /// <summary>Removes the instances that provably ended; one deadline of <paramref name="grace"/> for all of them.</summary>
    private async Task DropEndedAsync(UninstallStepContext context, List<ProcessInstance> remaining, TimeSpan grace, CancellationToken ct)
    {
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
    }

    private async Task<string> RequestAsync(UninstallStepContext context, ProcessInstance process, CancellationToken ct)
    {
        var fresh = await catalog.RefreshAsync(ct).ConfigureAwait(false);
        if (fresh.Find(context.Program.Id) is null)
        {
            return "TargetMissing";
        }

        var targets = await anchors.CaptureTargetsAsync(fresh, context.Program.Id, [], ct).ConfigureAwait(false);
        if (context.Targets.Primary.Anchors is { IsUninstallerUnusable: true } refused)
        {
            targets = targets.WithUnusableUninstaller(refused.ChromiumFolder); // F-057 FR-7: the same trust of the folder as in the search
        }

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
        var result = await manager.TerminateAsync(process, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        return result == CloseResult.Closed ? Terminated : result.ToString();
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

        var verdict = guard.EvaluatePath(process.Path, PathInputKind.Literal, isDirectory: false, new SafetyContext { Index = index });
        if (!verdict.IsAllowed || verdict.Target is not FileSystemTarget file || verdict.TargetLink != TargetLinkKind.None)
        {
            return verdict.Rule?.ToCode() ?? "UnsafePath";
        }

        var primary = index.Targets.Primary;
        if (!file.Path.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            // BUG-027-01: a helper that no record names. P-91: nobody is asked any more, so its place must speak for itself.
            || !(installRoots.Any(root => AnchorService.IsOwnByPlace(root, file.Path))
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

        if (!await journal.TryWriteAsync(new JournalEntry(JournalActionKind.ProcessClose, result)
        {
            OperationId = context.WorkflowId,
            Program = context.Program.ForJournal(),
            Target = process is null ? null : new JournalTarget(JournalTargetType.FileSystem, process.Path),
            Data = data,
        }, log).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Cannot record process closure.");
        }
    }
}
