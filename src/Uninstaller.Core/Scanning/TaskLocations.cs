using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-033: ONE definition of how the actions of a task are read and how the ownership is re-confirmed (FR-5), so the search and the
/// removal (F-051) cannot drift apart. Actions are only PARSED, never run. Pure apart from the normalizer and the read-only
/// abstractions. Thread-safe.
/// </summary>
internal static class TaskLocations
{
    /// <summary>
    /// The Path of an Exec action is ONE file path, the arguments are a separate field: it is either in one pair of quotes or
    /// has no quotes at all (then a space is part of the path). Anything else (a quote inside, trailing text) is ambiguous: null.
    /// The result is the quoted command that <see cref="ServiceLocations.ExeOf"/> reads by the strict rule.
    /// </summary>
    internal static string? QuotedCommandOf(string? path)
    {
        var text = path?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (text[0] == '"')
        {
            return text.Length > 2 && text[^1] == '"' && text.IndexOf('"', 1) == text.Length - 1 ? text : null;
        }

        return text.Contains('"', StringComparison.Ordinal) ? null : $"\"{text}\"";
    }

    /// <summary>F-051 / S-03: a task in the folder of Windows tasks (\Microsoft\Windows\…) is never removed or restored, whatever its exe says.</summary>
    internal static bool IsWindowsTaskPath(string? path) =>
        path is null || !path.StartsWith('\\') || path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)
        || path.Split('\\', StringSplitOptions.None).Skip(1).Any(s => s.Length == 0 || s is "." or "..");

    /// <summary>FR-2: the ONE executable an Exec action starts; null for any other action, a relative or ambiguous path, a per-user or unknown variable.</summary>
    public static NormalizedPath? ExeOf(ScheduledTaskAction action, PathNormalizer normalizer)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Kind == TaskActionKind.Exec && QuotedCommandOf(action.Path) is { } command ? ServiceLocations.ExeOf(command, normalizer) : null;
    }

    // R1-2 (FR-2 "shared host"): programs that run OTHER content (a script, a document, a command) given in the arguments. Such an exe,
    // wherever it lies (also in the folder of the removed program), proves nothing about the owner of the task.
    private static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msiexec", "schtasks",
        "python", "pythonw", "py", "pyw", "java", "javaw", "node", "deno", "bun", "perl", "ruby", "php", "lua", "wsl", "bash", "sh",
        "explorer", "conhost", "dllhost", "svchost", "taskhostw",
    };

    /// <summary>R1-2: is the executable a general-purpose host (shell, script engine, runtime)? By file name, at any location.</summary>
    public static bool IsSharedHost(NormalizedPath exe)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(exe.Value);
        return SharedHosts.Contains(name) || name.StartsWith("autohotkey", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>R1-2: every absolute path in the arguments lies in a fully trusted root of the target; one outside (a script of the user,
    /// a document, a path of someone else) means the exe only hosts foreign content, so the action proves nothing.</summary>
    public static bool ArgumentsStayInside(ForeignInstallIndex index, RemovalTarget target, ScheduledTaskAction action, PathNormalizer normalizer)
    {
        var roots = index.GetTargetRoots(target).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToList();
        return ArgumentPathsOf(action, normalizer).All(p => roots.Any(r => p.IsSameOrDescendantOf(r)));
    }

    /// <summary>S-06: the paths the ARGUMENTS mention (they never prove ownership, they only feed the conflict check).</summary>
    public static ImmutableArray<NormalizedPath> ArgumentPathsOf(ScheduledTaskAction action, PathNormalizer normalizer)
    {
        ArgumentNullException.ThrowIfNull(action);
        return QuotedCommandOf(action.Path) is { } command && !string.IsNullOrWhiteSpace(action.Arguments)
            ? ServiceLocations.ArgumentPathsOf($"{command} {action.Arguments}", normalizer)
            : [];
    }

    /// <summary>
    /// The ownership checks of F-051 on ONE read of the task (the fresh index of the run): the same actions as at the search (count, raw
    /// path and arguments, all Exec), every exe binds to the owner, is no Windows file (S-03), no link nor behind one (S-13), has no
    /// foreign owner (S-05) and no other program claims it or the paths of the arguments (S-06). Null = still ours; otherwise a reason code.
    /// </summary>
    public static string? Check(Finding finding, ScheduledTaskDefinition? fresh, ServiceChecks checks, IFileSystem files,
        ISystemEnvironment environment, PathNormalizer normalizer, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Target is not ScheduledTaskTarget task)
        {
            return "MissingSafetyData";
        }

        var proofs = finding.Evidence.Where(e => e.Kind == EvidenceKind.TaskAction)
            .Select(e => (Index: e.Data.TryGetValue(EvidenceDataKeys.TaskIndex, out var i) && int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1, Data: e.Data))
            .OrderBy(p => p.Index).ToList();
        if (proofs.Count == 0 || proofs.Select(p => p.Index).Where(i => i >= 0).Distinct().Count() != proofs.Count
            || proofs.Any(p => p.Index < 0 || !p.Data.ContainsKey(EvidenceDataKeys.TaskCommand)))
        {
            return "MissingSafetyData";
        }

        if (fresh is null || !string.Equals(fresh.Path, task.TaskPath, StringComparison.OrdinalIgnoreCase)
            || fresh.Actions.Count != proofs.Count || proofs.Select((p, i) => p.Index == i).Contains(false))
        {
            return "ObjectChanged";
        }

        if (IsWindowsTaskPath(task.TaskPath))
        {
            return "S-03"; // the tasks of Windows itself are never ours (F-051, O-1 of the review P-34)
        }

        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
            || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
        {
            return "CheckFailed"; // S-03 cannot be judged: nothing goes
        }

        var references = new List<NormalizedPath>();
        for (var i = 0; i < proofs.Count; i++)
        {
            var action = fresh.Actions[i];
            var data = proofs[i].Data;
            if (action.Kind != TaskActionKind.Exec
                || !string.Equals(action.Path, data[EvidenceDataKeys.TaskCommand], StringComparison.Ordinal)
                || !string.Equals(action.Arguments ?? string.Empty, data.GetValueOrDefault(EvidenceDataKeys.TaskArguments, string.Empty), StringComparison.Ordinal)
                || ExeOf(action, normalizer) is not { } exe || !ShortcutBinding.Binds(checks.Index, finding.Owner, exe))
            {
                return "ObjectChanged";
            }

            if (exe.IsSameOrDescendantOf(windows.Value))
            {
                return "S-03";
            }

            if (IsSharedHost(exe) || !ArgumentsStayInside(checks.Index, finding.Owner, action, normalizer))
            {
                return "ObjectChanged";
            }

            if (!ScanChecks.LinkFree(files, exe, log, "tasks") || !ScanChecks.TargetUsable(files, exe, log, "tasks"))
            {
                return "S-13";
            }

            references.Add(exe);
            references.AddRange(ArgumentPathsOf(action, normalizer));
        }

        if (references.Any(p => checks.Index.GetOwners(p).Programs.Any(o => o.Target is not null && o.Target != finding.Owner)))
        {
            return "S-05";
        }

        return checks.Resolver.FindConflicts(new ScheduledTaskTarget(task.TaskPath), finding.Confidence, references).IsEmpty ? null : "S-06";
    }

    /// <summary>FR-5, S-14: does the ownership still hold? The task is read again; it must exist and pass <see cref="Check"/> on the given
    /// FRESH index. Any change, disappearance or read failure means "not confirmed".</summary>
    public static async Task<bool> ReconfirmAsync(ITaskScheduler tasks, IFileSystem files, ISystemEnvironment environment,
        PathNormalizer normalizer, ForeignInstallIndex index, Finding finding, ILogger log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Target is not ScheduledTaskTarget task)
        {
            return false;
        }

        try
        {
            var fresh = await tasks.GetTaskAsync(task.TaskPath, ct).ConfigureAwait(false);
            return fresh is not null
                && Check(finding, fresh, new ServiceChecks(index, new OwnershipResolver(index, [])), files, environment, normalizer, log) is null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (tasks): task '{Path}' cannot be read again ({Kind}); the ownership is not confirmed.", task.TaskPath, e.Kind);
            return false;
        }
    }
}
