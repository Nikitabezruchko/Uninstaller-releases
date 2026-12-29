using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Packages;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-057 FR-7..FR-11 (S-11, P-109): the program's own uninstaller refused. The install folder of the primary target is removed without a
/// selection, through the ordinary search, guard, re-check, quarantine and journal; everything else is only offered in the list.
/// </summary>
public sealed partial class UninstallSession
{
    private NativeResult? _refused;
    private bool _searchIncomplete;

    // F-057 FR-5: a "stop" between the end of the uninstaller and the start of the automatic removal is remembered. Under _gate.
    private bool _holdStop;
    private bool _stopAsked;
    private RemovalSummary? _autoRemoval;
    private bool _nothingRemovable;
    private string? _heldBy;

    /// <summary>The install folders which were on disk at the refusal. A record that names a folder which was not there says nothing
    /// about where the files are (FR-10: "unknown").</summary>
    private ImmutableArray<string> _knownFolders = [];

    /// <summary>The program's own Uninstall records the search found, and the saves of the list: what the summary and FR-10 are judged by.</summary>
    private ImmutableArray<FindingTarget> _ownRecords = [];
    private ImmutableArray<string> _saves = [];

    private bool StopAsked
    {
        get
        {
            lock (_gate)
            {
                return _stopAsked;
            }
        }
    }

    private void ReleaseStop()
    {
        lock (_gate)
        {
            _holdStop = _stopAsked = false;
        }
    }

    private Task<UninstallSummary> CancelledByStopAsync(WorkflowStep step) => FinishAsync(WorkflowEnd.Cancelled, step, StepState.Cancelled, null);

    private bool CanFollowRefusal() =>
        _request is { Forced: false, Batch: null, UninstallOnly: false, Leftovers: null, IsLost: false }
        && !_isSystem && _targets is { Additional.Count: 0 } && _workflow.Forced is not null && _workflow.Files is not null
        && UninstallRefusal.Covers(Program);

    /// <summary>FR-7: fresh catalog and the checks of FR-2 → the step of F-047 again. Handled false — the ordinary handling of the
    /// outcome goes on; true with no summary — on to the search.</summary>
    private async Task<(bool Handled, UninstallSummary? Ended)> AfterRefusalAsync(NativeResult result, CancellationToken abort)
    {
        CatalogSnapshot fresh;
        ForeignInstallIndex index;
        var code = "CatalogRefreshFailed";
        try
        {
            fresh = await _workflow.Catalog.RefreshAsync(abort).ConfigureAwait(false);
            if (fresh.Find(Program.Id) is null)
            {
                // The record is gone by now: the ordinary way of a removed program, but only when the method confirms it.
                if (result.ExitCode is null || Classify((result = await _method!.RecheckAsync(result, abort).ConfigureAwait(false)).Outcome) != NativeAction.Proceed)
                {
                    return (false, null);
                }

                _native = result;
                EndStep(_uninstaller, StepState.Done);
                ReleaseStop(); // nothing is removed without a selection on this way
                return (true, null);
            }

            if ((await _workflow.Forced!.AssessAsync(Program, fresh, abort).ConfigureAwait(false)).Refusal is { } refusal)
            {
                _log.LogWarning("Uninstall workflow {Id}: the uninstaller of {Program} refused, but {Refusal}; the question is asked.", Id, Program.Id, refusal);
                return (false, null);
            }

            code = "IndexBuildFailed";
            var marked = _targets!.WithUnusableUninstaller(UninstallRefusal.ChromiumFolder(result.Executable!));
            index = await _workflow.Anchors.BuildIndexAsync(fresh, marked, abort).ConfigureAwait(false);
            if (!IsOwnUninstaller(index, result))
            {
                _log.LogWarning("Uninstall workflow {Id}: {Executable} is not an uninstaller of {Program} alone; the question is asked.", Id,
                    result.Executable, Program.Id);
                return (false, null);
            }

            _knownFolders = [.. OwnInstallFolders.Of(marked.Primary.Anchors).Select(p => p.Value).Where(Exists)];
            _targets = marked;
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            return (true, await CancelledByStopAsync(_uninstaller).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Uninstall workflow {Id}: no fresh data after the refusal ({Code}).", Id, code);
            if (code == "CatalogRefreshFailed")
            {
                return (false, null); // the question is asked
            }

            return (true, await FinishAsync(WorkflowEnd.Failed, _uninstaller, StepState.Failed, code).ConfigureAwait(false));
        }

        _refused = result;
        if (StopAsked)
        {
            return (true, await CancelledByStopAsync(_uninstaller).ConfigureAwait(false));
        }

        EndStep(_uninstaller, StepState.Failed);
        _log.LogWarning("Uninstall workflow {Id}: the uninstaller of {Program} refused ({Outcome}, code {Code}).", Id, Program.Id, result.Outcome,
            result.ExitCode ?? result.SystemError);

        for (var i = 0; i < _workflow.Plugins.Length; i++)
        {
            // Only the processes are closed again; the restore point is not repeated.
            if (_workflow.Plugins[i].Id != CloseProcessesStep.StepId)
            {
                continue;
            }

            var context = new UninstallStepContext(Program, _targets, index, fresh, false, _request.Interaction, Id);
            if (await RunStepAsync(_workflow.Plugins[i], Steps[i + 1], context, abort).ConfigureAwait(false) is { } ended)
            {
                return (true, ended);
            }
        }

        return (true, null);
    }

    /// <summary>FR-5: the file that was run speaks for the program only when no other program holds it - a launcher or a go-between
    /// of another one does not. A root of another program around the program's own install folder does not count.</summary>
    private bool IsOwnUninstaller(ForeignInstallIndex index, NativeResult result)
    {
        if (result.IsMsiexec)
        {
            return true;
        }

        if (result.ExecutablePath is not { } executable)
        {
            return false;
        }

        var own = index.Targets.Primary.Anchors.OwnRoots
            .Where(r => r.Source == AnchorRootSource.InstallLocation && executable.IsDescendantOf(r.Path))
            .Select(r => r.Path.Segments.Count).DefaultIfEmpty(0).Max();
        return !OwnInstallFolders.RootsAround(index, executable).Any(o => o.HasForeign && o.Root!.Segments.Count >= own);
    }

    /// <summary>FR-8..FR-10: the removal without a selection, then the list without what it took.</summary>
    private async Task<(WorkflowScan? List, UninstallSummary? Ended)> RemoveRefusedAsync(WorkflowScan scan, ForeignInstallIndex index,
        CancellationToken abort)
    {
        if (StopAsked)
        {
            return (null, await CancelledByStopAsync(_removal).ConfigureAwait(false));
        }

        var primary = _targets!.Primary;
        var keys = primary.Anchors.OwnUninstallKeys;
        _ownRecords = [.. scan.All.Select(f => f.Target).Where(t => t is RegistryKeyTarget key && keys.Contains(key.Key))];
        _saves = [.. scan.All.Where(f => f.Group == FindingGroup.Saves).Select(f => f.Target).OfType<FileSystemTarget>().Select(t => t.Path.Value)];

        ImmutableArray<Finding> taken = [];
        CancellationToken? removing = null; // the step stays running until the list is ready: "stop" reaches the recount too
        _searchIncomplete = scan.Result.Status != ScanStatus.Completed;
        if (AutoSelection(scan, index).IsEmpty)
        {
            _nothingRemovable = true;
            _heldBy = HolderOfFolder(scan, index);
            ReleaseStop();
        }
        else
        {
            var ct = BeginStep(_removal, abort); // cancelled from the start when "stop" came just now
            removing = ct;
            ReleaseStop();
            Emit(new AutoRemovalStarted(_refused!.ExitCode));
            var (summary, ended) = await ExecutePlanAsync((_, current) =>
            {
                taken = AutoSelection(scan, current);
                _heldBy = taken.IsEmpty ? HolderOfFolder(scan, current) : null; // something foreign came into the folder
                return taken;
            }, ct).ConfigureAwait(false);
            if (ended is not null)
            {
                return (null, ended);
            }

            _autoRemoval = summary;
            if (summary is null)
            {
                _nothingRemovable = true;
            }
            else if (summary.Cancelled || ct.IsCancellationRequested) // FR-8: "Stop" during the last item ends the run too
            {
                return (null, await FinishAsync(WorkflowEnd.Cancelled, _removal, StepState.Cancelled, null).ConfigureAwait(false));
            }
            else if (summary.FailureCode is { } failure)
            {
                return (null, await FinishAsync(WorkflowEnd.Failed, _removal, StepState.Failed, failure).ConfigureAwait(false));
            }
        }

        var removed = new HashSet<Finding>(taken, ReferenceEqualityComparer.Instance);
        var filesGone = FilesGone();
        ImmutableArray<Finding> findings = [.. scan.Result.Findings.SelectMany(f => Remaining(f, removed, filesGone))];
        ImmutableArray<NormalizedPath> roots = [.. taken.Select(f => f.Target).OfType<FileSystemTarget>().Where(t => t.IsDirectory).Select(t => t.Path)];
        if (removing is { } stop)
        {
            try
            {
                if (!roots.IsEmpty)
                {
                    findings = await Task.Run(() => (ImmutableArray<Finding>)[.. findings.Select(f => Resized(f, roots, stop))], stop)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The files are gone by now: the list of what is left is not lost, only its sizes stay as found.
            }

            EndStep(_removal, StepState.Pending); // the list may start it again
        }

        return (new WorkflowScan(scan.Result with { Findings = findings, Summary = FindingAssembler.Summarize(findings) }), null);
    }

    /// <summary>FR-8: the install folders which may go without a selection, with what the search ticked inside them (saves never).</summary>
    private ImmutableArray<Finding> AutoSelection(WorkflowScan scan, ForeignInstallIndex index)
    {
        // An incomplete search may have missed the saves inside the folder.
        if (scan.Result.Status != ScanStatus.Completed || index.Foreign.Any(p => OwnInstallFolders.IsUnplacedNamesake(index, p)))
        {
            return [];
        }

        var primary = index.Targets.Primary;
        var trusted = index.GetTargetRoots(primary).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToHashSet();
        var folders = OwnInstallFolders.Of(primary.Anchors)
            .Where(p => trusted.Contains(p) && OwnInstallFolders.ForeignAt(index, p).Count == 0 && !OwnInstallFolders.ForeignAbove(index, p).Any())
            .ToHashSet();
        var roots = scan.All.Where(f => ReferenceEquals(f.Owner, primary)
            && f is { Target: FileSystemTarget { IsDirectory: true }, Group: FindingGroup.Files, Confidence: Confidence.High, IsSelectable: true }
            && f.Contents is { Mode: not ContentMode.IfEmpty } // no contents: a link, only the link itself would go
            && folders.Contains(((FileSystemTarget)f.Target).Path)).ToList();
        if (roots.Count == 0)
        {
            return [];
        }

        var saves = scan.All.Where(f => f.Group == FindingGroup.Saves).Select(f => f.Target).OfType<FileSystemTarget>().Select(t => t.Path).ToList();
        var inside = scan.All.Where(f => ReferenceEquals(f.Owner, primary) && f.IsSelectedByDefault && f.Group != FindingGroup.Saves
            && f.Target is FileSystemTarget file && roots.Any(r => file.Path.IsDescendantOf(((FileSystemTarget)r.Target).Path))
            && !saves.Any(file.Path.IsSameOrDescendantOf));
        return [.. roots.Concat(inside).Distinct()];
    }

    /// <summary>FR-9: who holds the folder, for the summary.</summary>
    private static string? HolderOfFolder(WorkflowScan scan, ForeignInstallIndex index)
    {
        var folders = OwnInstallFolders.Of(index.Targets.Primary.Anchors).ToHashSet();
        var names = folders.SelectMany(p => OwnInstallFolders.ForeignAt(index, p).Concat(OwnInstallFolders.ForeignAbove(index, p))).Select(p => p.DisplayName)
            .Concat(index.Foreign.Where(p => OwnInstallFolders.IsUnplacedNamesake(index, p)).Select(p => p.DisplayName))
            .Concat(scan.All.Where(f => f.Target is FileSystemTarget file && folders.Contains(file.Path))
                .SelectMany(f => f.SkipReason?.Programs ?? []).Where(p => !FindingAssembler.IsByWordOnly(p)).Select(p => p.DisplayName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>What of a finding stays in the list: what is gone leaves, the saves below it move up; the record of the
    /// program is skipped while its files are there (FR-10).</summary>
    private IEnumerable<Finding> Remaining(Finding finding, HashSet<Finding> removed, bool filesGone)
    {
        ImmutableArray<Finding> children = [.. finding.Children.SelectMany(c => Remaining(c, removed, filesGone))];
        if ((removed.Contains(finding) && !(finding.Target is FileSystemTarget left && IsStillThere(left.Path.Value))) || (finding.Target is FileSystemTarget file
            && removed.Any(r => r.Target is FileSystemTarget root && file.Path.IsDescendantOf(root.Path)) && !Exists(file.Path.Value)))
        {
            return children;
        }

        var result = children.Length == finding.Children.Count && children.Zip(finding.Children).All(p => ReferenceEquals(p.First, p.Second))
            ? finding : finding.WithChildren(children);
        if (!filesGone && result.SkipReason is null && IsRecord(result.Target))
        {
            result = result.WithSkipReason(SkipReason.Create(SkipReasonKind.ProgramFilesRemain));
        }

        return [result];
    }

    /// <summary>FR-18: a folder of the list which the removal without a selection touched shows what is on disk now, without what
    /// stays out of it; unknown when that cannot be read.</summary>
    private Finding Resized(Finding finding, ImmutableArray<NormalizedPath> taken, CancellationToken ct)
    {
        ImmutableArray<Finding> children = [.. finding.Children.Select(c => Resized(c, taken, ct))];
        var result = children.Zip(finding.Children).All(p => ReferenceEquals(p.First, p.Second)) ? finding : finding.WithChildren(children);
        if (result.Target is not FileSystemTarget { IsDirectory: true } folder || result.SizeBytes is null
            || !taken.Any(t => folder.Path.IsSameOrDescendantOf(t) || t.IsDescendantOf(folder.Path)))
        {
            return result;
        }

        var excluded = (result.Contents?.Excluded ?? []).Select(e => e.Target).OfType<FileSystemTarget>()
            .Select(t => t.Path.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            return result.WithSize(SizeOf(folder.Path.Value));
        }
        catch (SystemIoException ex)
        {
            _log.LogInformation(ex, "Uninstall workflow {Id}: the size of {Path} cannot be read.", Id, folder.Path);
            return result.WithSize(null);
        }

        long SizeOf(string directory)
        {
            ct.ThrowIfCancellationRequested();
            return _workflow.Files!.GetEntry(directory) is null ? 0 : _workflow.Files.EnumerateDirectory(directory)
                .Where(child => !excluded.Contains(child.Path))
                .Sum(child => child.IsReparsePoint ? 0 : child.IsDirectory ? SizeOf(child.Path) : child.Length);
        }
    }

    private bool IsRecord(FindingTarget target)
    {
        var records = _targets!.Primary.Anchors.UninstallKeys;
        return target switch
        {
            RegistryKeyTarget key => records.Any(r => key.Key == r || key.Key.IsDescendantOf(r)),
            RegistryValueTarget value => records.Any(r => value.Key == r || value.Key.IsDescendantOf(r)),
            _ => false,
        };
    }

    /// <summary>Something besides the saves found by the search is left of what was taken; a read error is "yes".</summary>
    private bool IsStillThere(string path)
    {
        try
        {
            return !OnlySavesLeft(path);
        }
        catch (SystemIoException ex)
        {
            _log.LogInformation(ex, "Uninstall workflow {Id}: {Path} cannot be read.", Id, path);
            return true;
        }
    }

    /// <summary>A read error is "it is there" for the callers that decide about the record.</summary>
    private bool Exists(string path)
    {
        try
        {
            return _workflow.Files!.GetEntry(path) is not null;
        }
        catch (SystemIoException ex)
        {
            _log.LogInformation(ex, "Uninstall workflow {Id}: {Path} cannot be read.", Id, path);
            return true;
        }
    }

    /// <summary>FR-10: the install folder is known and nothing but saves found by the search is left of it on disk. Anything unknown
    /// (no folder, a read error, a drive that is not there) is "no".</summary>
    private bool FilesGone()
    {
        if (_knownFolders.IsEmpty)
        {
            return false;
        }

        try
        {
            return _knownFolders.All(OnlySavesLeft);
        }
        catch (SystemIoException ex)
        {
            _log.LogInformation(ex, "Uninstall workflow {Id}: the install folder cannot be read.", Id);
            return false;
        }
    }

    private bool OnlySavesLeft(string folder)
    {
        var files = _workflow.Files!;
        if (files.GetEntry(folder) is not { } entry)
        {
            return Path.GetPathRoot(folder) is { Length: > 0 } drive && files.GetEntry(drive) is not null;
        }

        return entry is { IsDirectory: true, IsReparsePoint: false } && HoldsSaves(folder) && AllSaves(folder);

        bool HoldsSaves(string directory) => _saves.Any(s => s.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase));

        bool AllSaves(string directory) => files.EnumerateDirectory(directory).All(child =>
            _saves.Contains(child.Path, StringComparer.OrdinalIgnoreCase)
            || (child is { IsDirectory: true, IsReparsePoint: false } && HoldsSaves(child.Path) && AllSaves(child.Path)));
    }

    /// <summary>FR-10 once more right before the list is executed.</summary>
    private ImmutableArray<Finding> RecordsToKeep(ImmutableArray<Finding> selected) =>
        selected.Any(f => IsRecord(f.Target)) && !FilesGone() ? [.. selected.Where(f => IsRecord(f.Target))] : [];

    private static RemovalSummary WithKeptRecords(RemovalSummary? summary, ImmutableArray<Finding> kept)
    {
        ImmutableArray<RemovalItemResult> items = [.. summary?.Items ?? [],
            .. kept.Select(f => new RemovalItemResult(f, RemovalStatus.Skipped, nameof(SkipReasonKind.ProgramFilesRemain)))];
        var byTarget = items.GroupBy(i => i.Finding.Owner).ToDictionary(g => g.Key, g => RemovalExecutor.Totals([.. g]));
        return summary is null
            ? new RemovalSummary(items, RemovalExecutor.Totals([.. items]), byTarget, false)
            : summary with { Items = items, Total = RemovalExecutor.Totals([.. items]), ByTarget = byTarget };
    }

    /// <summary>FR-11: the program is the same one; what is read from its files (and may be gone by now) is not compared.</summary>
    private static bool IsSameAfterRefusal(InstalledProgram fresh, InstalledProgram shown)
    {
        const ProgramTraits protective = ProgramTraits.System | ProgramTraits.NoLeftoverSearch | ProgramTraits.Launcher | ProgramTraits.AntiCheat;
        return fresh.SourceId == shown.SourceId && (fresh.Traits & protective) == (shown.Traits & protective)
            && fresh.LinkedKeys.AsSpan().SequenceEqual(shown.LinkedKeys.AsSpan())
            && fresh.Registrations.AsSpan().SequenceEqual(shown.Registrations.AsSpan())
            && fresh.Data.ProductCode == shown.Data.ProductCode && fresh.Data.SystemComponent == shown.Data.SystemComponent;
    }

    private RefusalSummary? BuildRefusal()
    {
        if (_refused is null)
        {
            return null;
        }

        var items = (_autoRemoval?.Items ?? []).Concat(_removalSummary?.Items ?? [])
            .Where(i => i.Status is RemovalStatus.Quarantined or RemovalStatus.DeletedPermanently or RemovalStatus.AlreadyAbsent)
            .Select(i => i.Finding.Target).ToHashSet();
        var entryRemoved = !_ownRecords.IsEmpty && _ownRecords.All(items.Contains);
        return new RefusalSummary(_refused.ExitCode, _autoRemoval, _nothingRemovable, _heldBy, FilesGone(), entryRemoved)
        {
            SearchIncomplete = _searchIncomplete,
        };
    }
}
