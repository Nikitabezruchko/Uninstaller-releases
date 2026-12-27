using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-033: registered tasks (all folders, also hidden and disabled) whose EVERY action starts the own exe of ONE removal target or a file
/// strictly inside its fully trusted root (FR-1…3). The target is the full path of the task; the name, the author, the arguments and the
/// working folder prove nothing. A task with no actions, with a COM handler or any other non-Exec action, a relative or ambiguous path,
/// a Windows file, a link or the actions of different programs is never proposed. Actions are parsed, never run. Removal is F-051 (the finding is selectable by the general rules of S-11).
/// One unreadable task is skipped, the rest are checked (FR-4). Only PROPOSES; read-only. Stateless.
/// </summary>
public sealed class TaskLeftoverProvider(
    ITaskScheduler tasks,
    IFileSystem files,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    ILogger<TaskLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "tasks";

    public string Id => "tasks";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Tasks];

    public async Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (tasks): no foreign-install index; nothing is proposed.");
            return [];
        }

        // A failure of the pass itself is the failure of the source: F-028 FR-11…12 reports it as "not checked".
        var reads = await tasks.GetTasksAsync(ct).ConfigureAwait(false);
        var windows = environment.GetKnownFolder(KnownFolder.Windows) is { } folder ? normalizer.Normalize(folder, PathInputKind.Literal).Value : null;
        if (windows is null)
        {
            log.LogInformation("Leftovers (tasks): the Windows folder is unknown; nothing is proposed (S-03).");
            return [];
        }

        var result = new List<Candidate>();
        foreach (var read in reads)
        {
            ct.ThrowIfCancellationRequested();
            if (read.Error is not null || read.Definition is null)
            {
                log.LogInformation("Leftovers (tasks): task '{Path}' cannot be read ({Kind}); skipped.", read.Path, read.Error);
            }
            else
            {
                Scan(context, index, read.Definition, windows, result);
            }
        }

        return result;
    }

    private void Scan(ScanContext context, ForeignInstallIndex index, ScheduledTaskDefinition task, NormalizedPath windows, List<Candidate> result)
    {
        if (string.IsNullOrWhiteSpace(task.Path) || task.Actions.Count == 0 || TaskLocations.IsWindowsTaskPath(task.Path))
        {
            return; // FR-2: no actions - nothing proves ownership
        }

        var exes = new List<NormalizedPath>(task.Actions.Count);
        foreach (var action in task.Actions)
        {
            // FR-2: a COM handler, a message, an unknown action or an unreadable path excludes the WHOLE task.
            if (TaskLocations.ExeOf(action, normalizer) is not { } exe || exe.IsSameOrDescendantOf(windows) || TaskLocations.IsSharedHost(exe))
            {
                return;
            }

            exes.Add(exe);
        }

        // FR-2: ONE owner for all the actions; actions of different programs exclude the task.
        // R1-3: the file system is asked only for a task that is already bound in memory.
        // R1-2: an action must not run foreign content (a script, a document) — its arguments stay inside the roots of the target.
        var bound = context.ScannedTargets
            .Where(t => exes.All(e => ShortcutBinding.Binds(index, t, e)) && task.Actions.All(a => TaskLocations.ArgumentsStayInside(index, t, a, normalizer)))
            .ToList();
        if (bound.Count == 0 || !exes.All(e => ScanChecks.LinkFree(files, e, log, Area) && ScanChecks.TargetUsable(files, e, log, Area)))
        {
            return;
        }

        foreach (var target in bound)
        {
            var evidence = new List<Evidence>(exes.Count);
            for (var i = 0; i < exes.Count; i++)
            {
                evidence.Add(ProofOf(index, target, task, i, exes[i]));
            }

            ImmutableArray<NormalizedPath> references = [.. exes, .. task.Actions.SelectMany(a => TaskLocations.ArgumentPathsOf(a, normalizer))]; // S-06: arguments too
            result.Add(new Candidate(new ScheduledTaskTarget(task.Path), FindingGroup.Tasks, evidence, references));
        }
    }

    private static Evidence ProofOf(ForeignInstallIndex index, RemovalTarget target, ScheduledTaskDefinition task, int position, NormalizedPath exe)
    {
        var action = task.Actions[position];
        var data = new List<KeyValuePair<string, string>>();
        if (index.GetTargetExecutables(target).Contains(exe))
        {
            data.Add(new(EvidenceDataKeys.Exe, exe.Value));
        }
        else
        {
            var root = index.GetTargetRoots(target).First(r => r.Trust == RootTrust.Full && exe.IsDescendantOf(r.Root.Path)).Root.Path;
            data.Add(new(EvidenceDataKeys.Root, root.Value));
            data.Add(new(EvidenceDataKeys.ReferencedPaths, exe.Value));
        }

        data.Add(new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand));
        data.Add(new(EvidenceDataKeys.TaskCommand, action.Path!));
        data.Add(new(EvidenceDataKeys.TaskArguments, action.Arguments ?? string.Empty));
        data.Add(new(EvidenceDataKeys.TaskIndex, position.ToString(CultureInfo.InvariantCulture)));
        return new Evidence(EvidenceKind.TaskAction, Confidence.High, target.Program, $"task:{task.Path}#{position}", data);
    }
}
