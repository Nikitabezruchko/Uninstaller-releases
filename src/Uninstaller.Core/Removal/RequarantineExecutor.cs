using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Removal;

/// <summary>
/// P-94 ("remove again"): restored objects go back into quarantine, as a NEW operation that is always a quarantine one. The program is
/// gone, so there is no evidence to search by; the proof is that the object is still exactly what this application removed and put back
/// (the fingerprint of the restore for files, the retained copy for the registry, services, tasks and rules). On top of that every
/// installed program of a freshly read catalog is foreign (S-05, S-06), and the guard, S-09 and S-13 are asked right before the action
/// (S-14). Any doubt keeps the object, with a reason. Never faults on one item.
/// </summary>
public sealed class RequarantineExecutor : IRequarantineExecutor, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly QuarantineStore _store;
    private readonly IServiceManager _services;
    private readonly ITaskScheduler _tasks;
    private readonly IFirewall _firewall;
    private readonly IJournal _journal;
    private readonly IAnchorService _anchors;
    private readonly ICatalogRefresh _catalog;
    private readonly PathNormalizer _normalizer;
    private readonly ILogger<RequarantineExecutor> _log;

    public RequarantineExecutor(QuarantineStore store, IServiceManager services, ITaskScheduler tasks, IFirewall firewall, IJournal journal,
        IAnchorService anchors, ICatalogRefresh catalog, PathNormalizer normalizer, ILogger<RequarantineExecutor> log)
    {
        _store = store;
        _services = services;
        _tasks = tasks;
        _firewall = firewall;
        _journal = journal;
        _anchors = anchors;
        _catalog = catalog;
        _normalizer = normalizer;
        _log = log;
    }

    public void Dispose() => _gate.Dispose();

    public Task<RequarantineSummary> RunAsync(RequarantineRequest request, IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => RunCoreAsync(request, progress, cancellationToken));
    }

    private IFileSystem Files => _store.Files;

    private IRegistry Registry => _store.Registry;

    private ISystemEnvironment Environment => _store.Environment;

    private async Task<RequarantineSummary> RunCoreAsync(RequarantineRequest request, IProgress<RestoreProgress>? progress, CancellationToken token)
    {
        var results = new List<RequarantineItemResult>();
        try
        {
            await _gate.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(results, true);
        }

        QuarantineSession? session = null;
        try
        {
            await _store.ReconcileAsync().WaitAsync(token);

            // The record can neither be restored nor purged while this runs.
            using var reservation = _store.TryBeginPurge(request.OperationId, byUser: true);
            if (reservation is null)
            {
                return new(results, false, "OperationInUse");
            }

            var record = (await _store.EnumerateAsync(token)).SingleOrDefault(r => r.OperationId == request.OperationId);
            if (Unavailable(record) is { } unavailable)
            {
                return new(results, false, unavailable);
            }

            var header = record!.Header!;
            var all = record.Parts.SelectMany(p => p.Items).ToList();
            var byId = all.ToDictionary(i => new RestoreId(i.ManifestPath, i.Number));
            var work = new List<(QuarantineItem Item, FindingTarget? Target)>();
            foreach (var id in (request.Selection ?? [.. byId.Where(p => p.Value.State == QuarantineItemState.Restored).Select(p => p.Key)]).Distinct())
            {
                if (byId.GetValueOrDefault(id) is { State: QuarantineItemState.Restored } item)
                {
                    work.Add((item, TargetOf(item)));
                }
                else
                {
                    results.Add(new(id, RemovalStatus.Skipped, "NotRestored"));
                }
            }

            if (work.Count == 0)
            {
                return new(results, false, "NothingRestored");
            }

            // Before anything moves: is the program here again, under this id or another one.
            var (index, refusal) = await IndexAsync(header.Info.Program, all, token);
            if (index is null)
            {
                return new(results, false, refusal);
            }

            var run = new Run(index, new SafetyContext { Index = index }, new OwnershipResolver(index, []), header.Info.Program,
                [.. all.Where(i => i.State == QuarantineItemState.Restored)], token);
            ProveMarkedFolders(run, work); // before the first move: the folders of the program are judged as they were found
            session = RemovalJournal.OpenQuarantineOnly(_store, header.Info.Program, header.Info.IsAdditionalTarget);
            if (!await JournalAsync(JournalActionKind.RemovalStarted, session, run, null, null, request.OperationId))
            {
                return new(results, false, "JournalUnavailable");
            }

            // The order of a removal; inside one kind the original order, so that what was inside a folder or a key goes first again.
            var ordered = work.OrderBy(w => w.Target is null ? int.MaxValue : RemovalExecutor.Order(w.Target))
                .ThenBy(w => w.Item.ManifestPath, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Item.Number).ToList();
            var done = 0;
            string? failure = null;
            var cancelled = false;
            foreach (var (item, target) in ordered)
            {
                cancelled |= token.IsCancellationRequested;
                var id = new RestoreId(item.ManifestPath, item.Number);
                if (cancelled || failure is not null)
                {
                    results.Add(new(id, RemovalStatus.NotExecuted, failure ?? "Cancelled"));
                    continue;
                }

                if (!await JournalAsync(JournalActionKind.RemovalPlanned, session, run, item, null, request.OperationId))
                {
                    failure = "JournalUnavailable";
                    results.Add(new(id, RemovalStatus.NotExecuted, failure));
                    continue;
                }

                Outcome outcome;
                try
                {
                    outcome = target is null ? Skip("InvalidMetadata") : await ProcessAsync(run, session, item, target);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled = true; // "Stop" inside the check of a big folder: nothing of it has been moved
                    outcome = new(RemovalStatus.NotExecuted, "Cancelled");
                }
#pragma warning disable CA1031 // Any doubt keeps the object (S-14); the other items go on.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    _log.LogError(e, "Requarantine: {Source} cannot be checked; it stays.", item.Source);
                    outcome = Skip("CheckFailed");
                }

                if (outcome.Status == RemovalStatus.Quarantined)
                {
                    if (StartupLocations.PairOf(item) is { IsMark: false } source)
                    {
                        run.MovedSources.Add(source.Key);
                    }

                    // After the move, never before: a failure here leaves a stale line in the list, not a lost object.
                    if (await _store.AppendAsync(item, QuarantineOutcome.Dismissed, DismissReasons.Requarantined, CancellationToken.None) is not null)
                    {
                        _log.LogError("Requarantine: {Source} is in quarantine again but the old record could not be updated.", item.Source);
                    }
                }

                if (!await JournalAsync(JournalActionKind.RemovalItemResult, session, run, item, outcome, request.OperationId))
                {
                    failure = "JournalUnavailable";
                }
                else if (outcome.Stop)
                {
                    failure = "ManifestWriteFailed";
                }

                results.Add(new(id, outcome.Status, outcome.Reason));
                progress?.Report(new(++done, ordered.Count));
            }

            await JournalAsync(JournalActionKind.RemovalFinished, session, run, null, null, request.OperationId);
            return new(results, cancelled, failure);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(results, true);
        }
        finally
        {
            session?.End();
            _gate.Release();
        }
    }

    private string? Unavailable(QuarantineRecord? record)
    {
        if (record is null)
        {
            return "MissingRecord";
        }

        if (record.Flags != QuarantineRecordFlags.None)
        {
            return record.Flags.ToString();
        }

        if (record.Header is null || string.IsNullOrWhiteSpace(record.Header.Info.Program.ProgramId)
            || record.Parts.Any(p => p.Header != record.Header))
        {
            return "InvalidHeader";
        }

        return record.Parts.All(p => _store.Roots.IsTrustedAsIs(p.RootPath)) ? null : "Untrusted";
    }

    /// <summary>The index of a freshly read catalog in which every program is foreign. A program with the name of the record under
    /// any other id means it was installed again: nothing is touched. The same under its own id, with one exception: it is listed
    /// only because this application restored its own leftover Uninstall key - proven by the key and by every folder it has.</summary>
    private async Task<(ForeignInstallIndex? Index, string? Refusal)> IndexAsync(QuarantineProgram program,
        List<QuarantineItem> items, CancellationToken token)
    {
        try
        {
            var snapshot = await _catalog.RefreshAsync(token);
            var id = new ProgramId(program.ProgramId);
            if (string.IsNullOrWhiteSpace(program.Name) || snapshot.Programs.Any(p => p.Id != id && SameName(program, p)))
            {
                return (null, "ProgramInstalledAgain");
            }

            if (snapshot.Find(id) is not null)
            {
                var anchors = (await _anchors.CaptureTargetsAsync(snapshot, id, [], token)).Primary.Anchors;
                if (!IsOwnLeftover(anchors, items, token))
                {
                    return (null, "ProgramStillListed");
                }

                snapshot = snapshot with { Programs = [.. snapshot.Programs.Where(p => p.Id != id)] };
            }

            return (await _anchors.BuildForeignOnlyIndexAsync(snapshot, token), null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Requarantine: the program list is not available; nothing is touched.");
            return (null, "ProgramListUnavailable");
        }
    }

    /// <summary>The names as the search compares them: without version and architecture, with and without the leading publisher word
    /// (the record does not keep the publisher, so the one of the listed program is used).</summary>
    private static bool SameName(QuarantineProgram mine, InstalledProgram other) =>
        other.Registrations.Prepend(other.Data).Select(d => (Name: d.DisplayName, d.Publisher))
            .Prepend((Name: other.DisplayName, other.Data.Publisher))
            .Any(theirs =>
            {
                var a = NameProfile.Create(mine.Name, mine.Publisher ?? theirs.Publisher, []);
                var b = NameProfile.Create(theirs.Name, theirs.Publisher, []);
                return PlainForms(a).Intersect(PlainForms(b), StringComparer.OrdinalIgnoreCase).Any()
                    || a.ExactNameForms.Intersect(b.ExactNameForms, StringComparer.OrdinalIgnoreCase).Any();
            });

    // Also names too short to be evidence, and "Vendor App" next to "App" by "Vendor": here a doubt keeps the objects.
    private static IEnumerable<string> PlainForms(NameProfile profile)
    {
        var words = profile.CleanName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            yield break;
        }

        yield return NameWords.Compact(profile.CleanName);
        if (words.Length > 1 && profile.CleanPublisher.Split(' ').Contains(words[0], StringComparer.OrdinalIgnoreCase))
        {
            yield return NameWords.Compact(string.Join(' ', words[1..]));
        }
    }

    /// <summary>The listed program is the leftover this application put back: its Uninstall keys are the restored ones, and it has
    /// folders, each of which holds exactly what was restored. No known folder proves nothing - an equal key may be a new install.</summary>
    private bool IsOwnLeftover(ProgramAnchors anchors, List<QuarantineItem> items, CancellationToken token)
    {
        var restored = items.Where(i => i.State == QuarantineItemState.Restored).ToList();
        if (anchors.UninstallKeys.IsDefaultOrEmpty || anchors.Roots.IsDefaultOrEmpty)
        {
            return false;
        }

        var keysAreOurs = anchors.UninstallKeys.All(key => restored.Any(i =>
            i.Kind == QuarantineItemKind.RegistryKey && RegistryItemData.TryDecode(i.Data) is { } info && info.Hive == key.Hive
            && info.PhysicalSubKey.Equals(key.PhysicalSubKey, StringComparison.OrdinalIgnoreCase)
            && CopyOf(i) is { Copy: { } copy } && LiveEquals(info.Hive, info.PhysicalSubKey, null, copy)));
        if (!keysAreOurs)
        {
            return false;
        }

        var unchanged = Unchanged(restored, token);
        var folders = restored.Where(i => i.Kind == QuarantineItemKind.Directory)
            .Select(i => i.ActualPath ?? i.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return anchors.Roots.All(root =>
            unchanged.Any(u => u.Value && root.Path.IsSameOrDescendantOf(u.Key)) || HoldsOnly(root.Path.Value, unchanged, folders, token));
    }

    /// <summary>The restored files, folders and links that are still as restored (true - a folder). A folder is compared without
    /// what was restored into it later by items of their own: their fingerprints speak for those.</summary>
    private Dictionary<NormalizedPath, bool> Unchanged(List<QuarantineItem> restored, CancellationToken token)
    {
        var unchanged = new Dictionary<NormalizedPath, bool>();
        var objects = restored.Where(i => QuarantineLayout.IsFileSystemKind(i.Kind) && i.RestoreProof is not null && i.ActualPath is not null)
            .Select(i => (Item: i, Path: PathNormalizer.RestorePath(i.ActualPath!)))
            .Where(o => o.Path is not null)
            .OrderByDescending(o => o.Path!.Value.Length); // the deepest first
        foreach (var (item, path) in objects)
        {
            var folder = item.Kind == QuarantineItemKind.Directory;
            if (RestoreProof.Capture(Files, path!.Value, token: token) == item.RestoreProof
                || (folder && RestoreProof.Capture(Files, path.Value, Without(unchanged.Keys, path), token) == item.RestoreProof))
            {
                unchanged[path] = folder;
            }
        }

        return unchanged;
    }

    private static HashSet<string> Without(IEnumerable<NormalizedPath> objects, NormalizedPath folder) =>
        objects.Where(p => p != folder && p.IsSameOrDescendantOf(folder)).Select(p => p.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every object inside the folder is one that was restored and is unchanged, or a folder of nothing but such objects.</summary>
    private bool HoldsOnly(string root, Dictionary<NormalizedPath, bool> unchanged, HashSet<string> folders, CancellationToken token)
    {
        // A restored folder that changed is not excused by what is left in it - at the root as anywhere inside.
        if (folders.Contains(root) || Files.GetQuarantineSource(root) is not { IsDirectory: true, IsReparsePoint: false })
        {
            return false;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            var empty = true;
            foreach (var child in Files.ListQuarantineSource(folder))
            {
                token.ThrowIfCancellationRequested();
                empty = false;
                if (PathNormalizer.RestorePath(child.Path) is not { } path)
                {
                    return false;
                }

                if (unchanged.ContainsKey(path))
                {
                    continue;
                }

                // A plain folder that is not an item of its own (a restored one that changed is not excused by its contents).
                if (child is not { IsDirectory: true, IsReparsePoint: false } || folders.Contains(path.Value))
                {
                    return false;
                }

                pending.Push(child.Path);
            }

            if (empty)
            {
                return false;
            }
        }

        return true;
    }

    // ---- what the item is now ----

    private FindingTarget? TargetOf(QuarantineItem item)
    {
        switch (item.Kind)
        {
            case QuarantineItemKind.File or QuarantineItemKind.Directory or QuarantineItemKind.Link:
                // Only where the restore really put it: after "keep both" the object at the source is another one.
                return PathNormalizer.RestorePath(item.ActualPath ?? item.Source) is { } path
                    ? new FileSystemTarget(path, item.Kind == QuarantineItemKind.Directory) : null;
            case QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue:
                if (RegistryItemData.TryDecode(item.Data) is not { } info)
                {
                    return null;
                }

                var key = new RegistryPath(info.Hive, info.PhysicalSubKey, info.View, info.PhysicalSubKey);
                return item.ValueName is null ? new RegistryKeyTarget(key) : new RegistryValueTarget(key, item.ValueName);
            case QuarantineItemKind.Service:
                return new ServiceTarget(item.Source);
            case QuarantineItemKind.ScheduledTask:
                return new ScheduledTaskTarget(item.Source);
            case QuarantineItemKind.FirewallRule:
                return new FirewallRuleTarget(item.Source);
            default:
                return null;
        }
    }

    private Task<Outcome> ProcessAsync(Run run, QuarantineSession session, QuarantineItem item, FindingTarget target) => target switch
    {
        FileSystemTarget file => Task.FromResult(MoveFile(run, session, item, file)),
        RegistryKeyTarget key => Task.FromResult(MoveRegistry(run, session, item, key.Key, target)),
        RegistryValueTarget value => Task.FromResult(MoveRegistry(run, session, item, value.Key, target)),
        ServiceTarget service => ServiceAsync(run, session, item, service),
        ScheduledTaskTarget task => TaskAsync(run, session, item, task),
        FirewallRuleTarget rule => FirewallAsync(run, session, item, rule),
        _ => Task.FromResult(Skip("UnsupportedKind")),
    };

    // ---- the ownership checks every kind shares ----

    /// <summary>Null - nothing speaks against it: the guard, no installed program owns the target or a path it names (S-05), none claims
    /// it even by one word (S-06).</summary>
    private string? Judge(Run run, FindingTarget target, IReadOnlyList<NormalizedPath> references, bool link = false,
        bool namesOwnExe = false, NormalizedPath? ownFolder = null)
    {
        var verdict = _store.Guard.Recheck(target, run.Context);
        if (!verdict.IsAllowed)
        {
            return verdict.Rule?.ToCode() ?? "S-19";
        }

        if (verdict.Target != target)
        {
            return "S-19";
        }

        if (link != (verdict.TargetLink == TargetLinkKind.ReparsePoint))
        {
            return "ObjectChanged";
        }

        // P-100, P-104: the same check as the search and the removal - a program that stays declares this folder or key.
        run.Claims ??= new UnityClaims(run.Index, [], Environment, Files, _normalizer, _log, run.Token);
        if (run.Claims.Claims(target) || run.Claims.IsUnknown(target))
        {
            return "S-06";
        }

        IEnumerable<NormalizedPath> paths = target is FileSystemTarget file ? [file.Path, .. references] : references;
        if (paths.Any(p => run.Index.GetOwners(p).Programs.Count > 0))
        {
            return "S-05";
        }

        // Low: the confidence of the original finding is not stored, so every conflict counts.
        // P-96: strictly inside the program's AppUserModelID folder one shared word does not count, as in the search (BUG-036-06).
        var conflicts = run.Resolver.FindConflicts(target, Confidence.Low, references);
        if (!conflicts.IsEmpty && !(target is FileSystemTarget inside && ownFolder is not null && inside.Path.IsDescendantOf(ownFolder)
            && SharedWordsOnly(inside.Path.Name, conflicts)))
        {
            return "S-06";
        }

        return AncestorsClaimed(run, target, namesOwnExe) ? "S-06" : null;
    }

    /// <summary>A folder or key above the target carries the exact name (or code) of an installed program, or the name of its
    /// publisher: the target is in data that program may use. The publisher does not count when the way from that folder down to the
    /// target passes a name that is exactly the record's program ("Vendor\Vendor App\..." is its own) or the value names the
    /// program's own exe (P-95: the keys above such a list are Windows' own, "Microsoft" on the way says nothing).</summary>
    private static bool AncestorsClaimed(Run run, FindingTarget target, bool namesOwnExe)
    {
        var own = NameProfile.Create(run.Program.Name, run.Program.Publisher, []);
        bool Own(string name, NameSubject subject) => own.Match(name, subject).Kind == NameMatchKind.ExactProgramName;

        bool Claimed(FindingTarget above, bool ownBelow) => run.Resolver.FindConflicts(above, Confidence.Low, [])
            .Any(c => c.Evidence.Any(e => e.Kind is EvidenceKind.ExactProgramName or EvidenceKind.MsiProductCode or EvidenceKind.PackageFamilyName
                || (!ownBelow && e.Kind is EvidenceKind.ExactPublisherName or EvidenceKind.CommonPublisherName)));

        if (target is FileSystemTarget file)
        {
            var passed = Own(file.Path.Name, file.IsDirectory ? NameSubject.Directory : NameSubject.File);
            for (var path = file.Path.Parent; path is not null && !path.IsVolumeRoot; path = path.Parent)
            {
                if (Claimed(new FileSystemTarget(path, IsDirectory: true), passed))
                {
                    return true;
                }

                passed |= Own(path.Name, NameSubject.Directory);
            }

            return false;
        }

        var value = target as RegistryValueTarget;
        var key = target is RegistryKeyTarget k ? k.Key.Parent : value?.Key;
        var below = value is not null ? namesOwnExe || Own(value.ValueName, NameSubject.RegistryKey)
            : target is RegistryKeyTarget whole && Own(whole.Key.Name, NameSubject.RegistryKey);
        for (; key is not null && !key.IsHiveRoot; key = key.Parent)
        {
            if (Claimed(new RegistryKeyTarget(key), below))
            {
                return true;
            }

            below |= Own(key.Name, NameSubject.RegistryKey);
        }

        return false;
    }

    private bool IsShared(Run run, NormalizedPath path) => _store.Guard.FindSharedUse(path, run.Context, isRecheck: true) is not null;

    // ---- files ----

    private Outcome MoveFile(Run run, QuarantineSession session, QuarantineItem item, FileSystemTarget target)
    {
        if (item.RestoreProof is not { } proof || item.ActualPath is null)
        {
            return Skip("NoRestoreProof");
        }

        var path = target.Path.Value;
        if (Files.GetQuarantineSource(path) is not { } entry)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        if (Files.GetQuarantineSourceIdentity(path) is not { } identity || RestoreProof.Capture(Files, path, token: run.Token) != proof)
        {
            return Skip("ObjectChanged");
        }

        var link = item.Kind == QuarantineItemKind.Link;
        if (VolumePolicy.Resolve(Environment, target.Path.RootValue) is null)
        {
            return Skip("UnsupportedVolume");
        }

        // P-96: a restored object of the folder of the program's AppUserModelID goes only while the whole proof still holds.
        var marked = MarkOf(run, item, target);
        if (AppUserModelFolder.HasMark(item.Data) && (marked is null || !run.Proven.GetValueOrDefault(marked.Folder)))
        {
            return Skip("S-06");
        }

        var own = marked?.Folder;
        if (Judge(run, target, link ? [] : ShortcutReferences(target.Path, entry), link, ownFolder: own) is { } refusal)
        {
            return Skip(refusal);
        }

        if (item.Kind == QuarantineItemKind.Directory && ContentRefusal(run, target.Path, own) is { } inside)
        {
            return Skip(inside);
        }

        var size = item.Kind == QuarantineItemKind.File ? entry.Length : link ? 0 : item.SizeBytes;
        var folder = item.Kind == QuarantineItemKind.Directory;
        var result = session.MoveChecked(path, item.Kind, size, identity,
            () => RestoreProof.Capture(Files, path) == proof && !(folder && SharedInside(run, path)),
            AppUserModelFolder.MarkOf(item.Data),
            // S-10: the fingerprint once more where nothing can be added to the folder (its paths are relative).
            folder ? slot => RestoreProof.Capture(Files, slot) == proof : null);
        if (result.ChangedInQuarantine)
        {
            return new(RemovalStatus.Failed, RemovalItemResult.ChangedDuringMove, result.StopOperation);
        }

        if (result.Status == FileMoveStatus.Moved)
        {
            return new(RemovalStatus.Quarantined, Stop: result.StopOperation);
        }

        var reason = result.Status == FileMoveStatus.UnsupportedVolume ? "UnsupportedVolume"
            : result.Remaining.Count == 0 ? "ManifestWriteFailed"
            : result.Remaining[0].Reason == IoErrorKind.WrongEntryType ? "ObjectChanged"
            : result.Remaining[0].Reason.ToString();
        return new(RemovalStatus.Failed, reason, result.StopOperation);
    }

    /// <summary>S-09 once more right before the move of a folder: a counter may have grown since its contents were judged.</summary>
    private bool SharedInside(Run run, string folder)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out var current))
        {
            foreach (var child in Files.ListQuarantineSource(current))
            {
                if (child is { IsDirectory: true, IsReparsePoint: false })
                {
                    pending.Push(child.Path);
                }
                else if (!child.IsDirectory && (PathNormalizer.RestorePath(child.Path) is not { } path || IsShared(run, path)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The target of a shortcut: a link into an installed program keeps the shortcut (S-05).</summary>
    private IReadOnlyList<NormalizedPath> ShortcutReferences(NormalizedPath path, FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsReparsePoint || entry.Length > ShortcutFile.MaxLength
            || !path.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return ShortcutFile.ReadTarget(Files.ReadAllBytes(path.Value)) is { } stored
            && _normalizer.Normalize(stored, PathInputKind.Literal).Value is { } target ? [target] : [];
    }

    /// <summary>Everything inside a folder is judged as the search judges contents: guard, foreign roots, names. Inside a folder named
    /// exactly after the program one shared word does not give an element away (BUG-036-06).</summary>
    private string? ContentRefusal(Run run, NormalizedPath root, NormalizedPath? ownFolder)
    {
        if (run.Index.GetProgramsWithRootsBelow(root).Count > 0)
        {
            return "S-05";
        }

        var own = NameProfile.Create(run.Program.Name, run.Program.Publisher, []).Match(root.Name, NameSubject.Directory).Kind
            == NameMatchKind.ExactProgramName || ownFolder is not null; // the object is that folder or inside it
        var pending = new Stack<string>();
        pending.Push(root.Value);
        while (pending.TryPop(out var folder))
        {
            foreach (var child in Files.ListQuarantineSource(folder))
            {
                run.Token.ThrowIfCancellationRequested();
                if (PathNormalizer.RestorePath(child.Path) is not { } path)
                {
                    return "S-19";
                }

                var target = new FileSystemTarget(path, child.IsDirectory);
                var verdict = _store.Guard.Recheck(target, run.Context);
                if (!verdict.IsAllowed)
                {
                    return verdict.Rule?.ToCode() ?? "S-19";
                }

                // BUG-049-02: a subfolder of an element-wise folder is one record, so its contents get the claims check of an element.
                if (run.Claims is { } claims && (claims.Claims(target) || claims.IsUnknown(target)))
                {
                    return "S-06";
                }

                var references = ShortcutReferences(path, child);
                if (references.Prepend(path).Any(p => run.Index.GetOwners(p).Programs.Count > 0))
                {
                    return "S-05";
                }

                var conflicts = run.Resolver.FindConflicts(target, Confidence.Low, references);
                if (!conflicts.IsEmpty && !(own && SharedWordsOnly(path.Name, conflicts)))
                {
                    return "S-06";
                }

                if (child is { IsDirectory: true, IsReparsePoint: false })
                {
                    pending.Push(child.Path);
                }
            }
        }

        return null;
    }

    private static bool SharedWordsOnly(string name, IEnumerable<ConflictingProgram> conflicts) =>
        conflicts.All(c => c.Evidence.All(e => e.Kind == EvidenceKind.NameToken) && !OwnedFolderContent.CarriesFullName(name, c.DisplayName));

    private AppUserModelFolder.Proof? MarkOf(Run run, QuarantineItem item, FileSystemTarget target) => AppUserModelFolder.Marked(
        item.Data, target.Path, NameProfile.Create(run.Program.Name, run.Program.Publisher, []), Environment, _normalizer);

    private void ProveMarkedFolders(Run run, List<(QuarantineItem Item, FindingTarget? Target)> work)
    {
        Dictionary<NormalizedPath, bool>? unchanged = null;
        HashSet<string>? folders = null;
        bool OnlyRestored(NormalizedPath root)
        {
            unchanged ??= Unchanged(run.Restored, run.Token);
            folders ??= run.Restored.Where(i => i.Kind == QuarantineItemKind.Directory)
                .Select(i => i.ActualPath ?? i.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return unchanged.Any(u => u.Value && root.IsSameOrDescendantOf(u.Key)) || HoldsOnly(root.Value, unchanged, folders, run.Token);
        }

        foreach (var (item, target) in work)
        {
            if (target is not FileSystemTarget file || MarkOf(run, item, file) is not { } proof || run.Proven.ContainsKey(proof.Folder))
            {
                continue;
            }

            try
            {
                run.Proven[proof.Folder] = AppUserModelFolder.StillProven(run.Index, run.Resolver, run.Program, proof, OnlyRestored,
                    Environment, Files, _normalizer, _log);
            }
#pragma warning disable CA1031 // Any doubt keeps the objects (S-14).
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _log.LogError(e, "Requarantine: {Folder} cannot be checked; it stays.", proof.Folder);
                run.Proven[proof.Folder] = false;
            }
        }
    }

    // ---- registry ----

    private (RegistryItemInfo Info, RegistrySnapshot? Copy)? CopyOf(QuarantineItem item)
    {
        if (new RegistryBackupReader(Environment).Parse(item) is not { } info
            || !RegistryViewMapping.ToPhysical(info.Hive, info.View, info.PhysicalSubKey)
                .Equals(info.PhysicalSubKey, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return (info, RegistryBackupReader.ReadCopy(item, info, Files));
    }

    private bool LiveEquals(RegistryHive hive, string subKey, string? valueName, RegistrySnapshot copy)
    {
        var (snapshot, _) = valueName is null
            ? RegistrySnapshotReader.ReadKey(Registry, hive, subKey)
            : RegistrySnapshotReader.ReadValue(Registry, hive, subKey, valueName);
        return snapshot is not null && copy.ContentEquals(snapshot);
    }

    private Outcome MoveRegistry(Run run, QuarantineSession session, QuarantineItem item, RegistryPath key, FindingTarget target)
    {
        if (CopyOf(item) is not { } read)
        {
            return Skip("InvalidMetadata");
        }

        if (read.Copy is not { } copy)
        {
            return Skip("NoBackup");
        }

        var (info, _) = read;
        if (Registry.GetKeyInfo(info.Hive, RegistryView.Registry64, info.PhysicalSubKey) is not { } live)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        if (live.IsLink)
        {
            return Skip("S-04");
        }

        if (item.ValueName is { } name && Registry.GetValueBytes(info.Hive, RegistryView.Registry64, info.PhysicalSubKey, name) is null)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        if (!LiveEquals(info.Hive, info.PhysicalSubKey, item.ValueName, copy))
        {
            return Skip("ObjectChanged");
        }

        // F-034 FR-4: a startup mark only after its source went in this run.
        if (StartupLocations.PairOf(item) is { IsMark: true } mark && !run.MovedSources.Contains(mark.Key))
        {
            return Skip("SourceKept");
        }

        var references = new List<NormalizedPath>();
        var location = SharedRegistryLocations.Classify(key);
        NormalizedPath? layersExe = null;
        if (location == SharedLocation.CompatibilityLayers)
        {
            var bytes = copy.Keys[0].Values.FirstOrDefault(v => v.Name.Equals(item.ValueName, StringComparison.OrdinalIgnoreCase))?.Value;
            if (item.ValueName is not { } layersName || bytes is null
                || RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()) is not RegistryStringValue
                || SharedRegistryLocations.PathFromName(key, layersName, _normalizer) is not { } exe
                || !ScanChecks.CompatibilityExeAbsent(Files, Environment, exe, _log))
            {
                return Skip("S-08");
            }

            layersExe = exe;
        }

        var paths = new RegistryValuePathReader(_normalizer);
        foreach (var (subKey, value) in copy.Keys.SelectMany(k => k.Values.Select(v => (k, v))))
        {
            var decoded = RegistryValueCodec.Decode(value.Value.TypeCode, value.Value.Data.AsSpan());
            references.AddRange(paths.Read(decoded));
            references.AddRange(StartupLocations.ArgumentPathsOf(decoded, _normalizer));
            if (subKey.RelativePath.Length == 0 && SharedRegistryLocations.PathFromName(key, value.Name, _normalizer) is { } named)
            {
                references.Add(named);
            }
        }

        if (AssociationLocations.IsResetItem(item))
        {
            var (reset, rejected) = RegistryRestore.ResetTarget(copy, key);
            if (rejected is not null)
            {
                return Skip("S-16");
            }

            if (RegistryRestore.ProgIdUnsafe(_store, new RestoreAction(item, FileConflictPolicy.Skip, run.Context) { Store = _store }, reset!) is { } unsafeProgId)
            {
                return Skip(unsafeProgId.Reason ?? "S-16");
            }

            target = reset!;
        }

        var namesOwnExe = layersExe is not null || (item.ValueName is { } listed && NamesOwnExe(run, key, listed));
        if (Judge(run, target, references, namesOwnExe: namesOwnExe) is { } refusal)
        {
            return Skip(refusal);
        }

        if (location == SharedLocation.SharedDlls && target is RegistryValueTarget counter)
        {
            var content = new RemovalContent(Files, Registry, Environment, _normalizer, _store.Guard, run.Index, [], _log);
            if (content.SharedDllRefusal(counter, copy.Keys[0].Values[0].Value) is not null)
            {
                return Skip("S-09");
            }
        }

        if (item.ValueName is null)
        {
            // A ProgID tree stays while any extension is bound to it (S-16).
            if (AssociationLocations.RoleOf(key) == ClassesRole.ProgId && AssociationLocations.BindingsRemain(Registry, key.Name))
            {
                return Skip("BindingRemains");
            }

            // The keys inside are judged as the contents of a key are.
            foreach (var relative in copy.Keys.Select(k => k.RelativePath).Where(r => r.Length > 0))
            {
                var sub = info.PhysicalSubKey + "\\" + relative;
                var child = new RegistryKeyTarget(new RegistryPath(info.Hive, sub, info.View, sub));
                var verdict = _store.Guard.Recheck(child, run.Context);
                if (!verdict.IsAllowed)
                {
                    return Skip(verdict.Rule?.ToCode() ?? "S-19");
                }

                if (!run.Resolver.FindConflicts(child, Confidence.High, []).IsEmpty)
                {
                    return Skip("S-06");
                }
            }
        }

        // What a restore needs besides the address (the original owner of a reset handler).
        var extra = item.Data.Where(p => p.Key is not (RegistryItemData.HiveKey or RegistryItemData.ViewKey or RegistryItemData.KeyKey
            or RegistryItemData.SidKey)).ToDictionary(p => p.Key, p => p.Value);
        var result = session.QuarantineChecked(key, item.ValueName, current => copy.ContentEquals(current)
            && (layersExe is null || ScanChecks.CompatibilityExeAbsent(Files, Environment, layersExe, _log)), extra.Count == 0 ? null : extra);
        return result.Status switch
        {
            RegistryQuarantineStatus.Quarantined => new(RemovalStatus.Quarantined, Stop: result.StopOperation),
            RegistryQuarantineStatus.PartiallyDeleted => new(RemovalStatus.Failed, "PartiallyDeleted", result.StopOperation),
            RegistryQuarantineStatus.SkippedRegistryLink => new(RemovalStatus.Skipped, "S-04", result.StopOperation),
            _ when result.Error == RegistryQuarantineError.NotFound => new(RemovalStatus.AlreadyAbsent, Stop: result.StopOperation),
            _ when result.Error == RegistryQuarantineError.ObjectChanged => new(RemovalStatus.Skipped, "ObjectChanged", result.StopOperation),
            _ => new(RemovalStatus.Failed, result.IoError?.ToString() ?? result.Error?.ToString() ?? "CheckFailed", result.StopOperation),
        };
    }

    /// <summary>P-95: a value of a Windows list named after an exe (MuiCache, SharedDLLs, Compatibility Assistant) proves its owner by itself while that
    /// exe is gone, or is the very one this record restored and it has not changed. Anything else there proves nothing. Whether an
    /// installed program has a claim to the exe is judged as for any target (S-05, S-06).</summary>
    private bool NamesOwnExe(Run run, RegistryPath key, string valueName)
    {
        if (SharedRegistryLocations.PathFromName(key, valueName, _normalizer) is not { } exe
            || !exe.Value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || VolumePolicy.Resolve(Environment, exe.RootValue) is null
            || !ScanChecks.LinkFree(Files, exe, _log, "requarantine"))
        {
            return false;
        }

        if (Files.GetQuarantineSource(exe.Value) is null)
        {
            return true;
        }

        // Read right here, for every value (S-14). Only what covers the exe: itself, the folders above it and, so that a folder
        // can be compared without them, the objects inside those folders.
        var restored = run.Restored.Select(i => (Item: i, Path: PathNormalizer.RestorePath(i.ActualPath ?? i.Source))).ToList();
        var above = restored.Where(r => r.Item.Kind == QuarantineItemKind.Directory && r.Path is not null && exe.IsSameOrDescendantOf(r.Path))
            .Select(r => r.Path!).ToList();
        var related = restored.Where(r => r.Path is not null && (r.Path == exe || above.Any(r.Path.IsSameOrDescendantOf)))
            .Select(r => r.Item).ToList();
        return Unchanged(related, run.Token).Any(u => u.Value ? exe.IsSameOrDescendantOf(u.Key) : u.Key == exe);
    }

    // ---- services, tasks, firewall rules ----

    private NormalizedPath? WindowsFolder() => Environment.GetKnownFolder(KnownFolder.Windows) is { } folder
        ? _normalizer.Normalize(folder, PathInputKind.Literal).Value : null;

    /// <summary>S-03, S-09, S-13 on the programs a service, a task or a rule runs.</summary>
    private string? ProgramRefusal(Run run, NormalizedPath exe, IReadOnlyList<NormalizedPath> references)
    {
        if (WindowsFolder() is not { } windows)
        {
            return "CheckFailed";
        }

        if (exe.IsSameOrDescendantOf(windows))
        {
            return "S-03";
        }

        if (!ScanChecks.LinkFree(Files, exe, _log, "requarantine") || !ScanChecks.TargetUsable(Files, exe, _log, "requarantine"))
        {
            return "S-13";
        }

        return references.Any(p => IsShared(run, p)) ? "S-09" : null;
    }

    private async Task<Outcome> ServiceAsync(Run run, QuarantineSession session, QuarantineItem item, ServiceTarget target)
    {
        if (!SlotCopy.IsOurItem(item, QuarantineItemKind.Service, Environment)
            || SlotCopy.Read(item, Files, ServiceBackup.Decode) is not { } copy || !ServiceRestore.IsOfItem(copy, item))
        {
            return Skip("NoBackup");
        }

        if (await _services.GetDetailsAsync(copy.Name, CancellationToken.None) is not { } live)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        if (ServiceBackup.Differences(copy, live).Count > 0 || live.Kind != ServiceKind.OwnProcess)
        {
            return Skip("ObjectChanged");
        }

        if (ServiceLocations.ExeOf(live.BinaryPath, _normalizer) is not { } exe)
        {
            return Skip("InvalidCommand");
        }

        NormalizedPath[] references = [exe, .. ServiceLocations.ArgumentPathsOf(live.BinaryPath, _normalizer)];
        if ((ProgramRefusal(run, exe, references) ?? Judge(run, target, references)) is { } refusal)
        {
            return Skip(refusal);
        }

        var result = await session.QuarantineServiceChecked(_services, copy.Name,
            now => ServiceBackup.Differences(copy, now).Count == 0 && now.Kind == ServiceKind.OwnProcess
                && string.Equals(now.BinaryPath, live.BinaryPath, StringComparison.Ordinal) ? null : "ObjectChanged",
            ServiceQuarantine.StopTimeout, ServiceQuarantine.GoneTimeout);
        return new(result.Status switch
        {
            ServiceQuarantineStatus.Quarantined => RemovalStatus.Quarantined,
            ServiceQuarantineStatus.Absent => RemovalStatus.AlreadyAbsent,
            ServiceQuarantineStatus.Refused => RemovalStatus.Skipped,
            _ => RemovalStatus.Failed,
        }, result.Reason, result.StopOperation);
    }

    private async Task<Outcome> TaskAsync(Run run, QuarantineSession session, QuarantineItem item, ScheduledTaskTarget target)
    {
        if (!SlotCopy.IsOurItem(item, QuarantineItemKind.ScheduledTask, Environment)
            || SlotCopy.Read(item, Files, TaskBackup.Decode) is not { } copy || !TaskRestore.IsOfItem(copy, item))
        {
            return Skip("NoBackup");
        }

        if (TaskLocations.IsWindowsTaskPath(copy.Path))
        {
            return Skip("S-03");
        }

        if (await _tasks.GetTaskDetailsAsync(copy.Path, CancellationToken.None) is not { } live)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        if (TaskBackup.Differences(copy, live).Count > 0)
        {
            return Skip("ObjectChanged");
        }

        var references = new List<NormalizedPath>();
        foreach (var action in TaskXml.Parse(copy.Xml)!.Actions)
        {
            if (TaskLocations.ExeOf(action, _normalizer) is not { } exe)
            {
                return Skip("InvalidCommand");
            }

            NormalizedPath[] own = [exe, .. TaskLocations.ArgumentPathsOf(action, _normalizer)];
            if (ProgramRefusal(run, exe, own) is { } unsafeProgram)
            {
                return Skip(unsafeProgram);
            }

            references.AddRange(own);
        }

        if (Judge(run, target, references) is { } refusal)
        {
            return Skip(refusal);
        }

        var result = await session.QuarantineTaskChecked(_tasks, copy.Path,
            now => TaskBackup.Differences(copy, now).Count == 0 ? null : "ObjectChanged");
        return new(result.Status switch
        {
            TaskQuarantineStatus.Quarantined => RemovalStatus.Quarantined,
            TaskQuarantineStatus.Absent => RemovalStatus.AlreadyAbsent,
            TaskQuarantineStatus.Refused => RemovalStatus.Skipped,
            _ => RemovalStatus.Failed,
        }, result.Reason, result.StopOperation);
    }

    private async Task<Outcome> FirewallAsync(Run run, QuarantineSession session, QuarantineItem item, FirewallRuleTarget target)
    {
        if (!SlotCopy.IsOurItem(item, QuarantineItemKind.FirewallRule, Environment)
            || SlotCopy.Read(item, Files, FirewallBackup.DecodeAll) is not { } copy || !FirewallRestore.IsOfItem(copy, item))
        {
            return Skip("NoBackup");
        }

        var name = copy[0].Name;
        var live = await _firewall.GetRuleDetailsAsync(name, CancellationToken.None);
        if (live.Matches == 0)
        {
            return new(RemovalStatus.AlreadyAbsent);
        }

        // P-105: the rules of the name must be exactly the restored ones, nothing more and nothing less.
        if (live.Matches != copy.Length || live.Rules.Count != copy.Length
            || live.Rules.Any(r => r.Unreadable.Count > 0 || r.Definition.Source != FirewallRuleSource.Local)
            || FirewallBackup.Missing(copy, live.Rules.Select(r => r.Data), out var foreign).Count > 0 || foreign)
        {
            return Skip("ObjectChanged");
        }

        var exes = new List<NormalizedPath>();
        foreach (var rule in live.Rules)
        {
            if (FirewallLocations.ExeOf(rule.Data.ApplicationName, _normalizer) is not { } exe)
            {
                return Skip("InvalidCommand");
            }

            if (!exes.Contains(exe))
            {
                exes.Add(exe);
            }
        }

        if ((exes.Select(exe => ProgramRefusal(run, exe, exes)).FirstOrDefault(r => r is not null) ?? Judge(run, target, exes)) is { } refusal)
        {
            return Skip(refusal);
        }

        var checkedRules = live.Rules.Select(r => r.Definition).ToList();
        var result = await session.QuarantineFirewallRuleChecked(_firewall, name, reads =>
        {
            var same = reads.Where(r => FirewallLocations.SameName(r.Name, name)).ToList();
            var unpaired = checkedRules.ToList();
            return same.Count == checkedRules.Count && same.All(r => r.Definition is { } d && unpaired.Remove(d)) ? null : "ObjectChanged";
        });
        return new(result.Status switch
        {
            FirewallQuarantineStatus.Quarantined => RemovalStatus.Quarantined,
            FirewallQuarantineStatus.Absent => RemovalStatus.AlreadyAbsent,
            FirewallQuarantineStatus.Refused => RemovalStatus.Skipped,
            _ => RemovalStatus.Failed,
        }, result.Reason, result.StopOperation);
    }

    // ---- journal (S-18) ----

    private async Task<bool> JournalAsync(JournalActionKind kind, QuarantineSession session, Run run, QuarantineItem? item,
        Outcome? outcome, Guid from)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal) { ["requarantineOf"] = from.ToString("D") };
        if (item is not null)
        {
            data["sizeBytes"] = item.SizeBytes.ToString(CultureInfo.InvariantCulture);
        }

        if (outcome is not null)
        {
            data["status"] = outcome.Status.ToString();
            if (outcome.Reason is { } reason)
            {
                data["reason"] = reason;
            }
        }

        var entry = new JournalEntry(kind, outcome?.Status switch
        {
            RemovalStatus.Failed => JournalResult.Error,
            RemovalStatus.NotExecuted => JournalResult.Cancelled,
            RemovalStatus.Skipped or RemovalStatus.AlreadyAbsent => JournalResult.Skipped,
            _ => JournalResult.Ok,
        })
        {
            OperationId = session.OperationId,
            Program = new JournalProgram(run.Program.Name, run.Program.Version, run.Program.Publisher),
            Target = item is null ? null : new JournalTarget(QuarantineStore.TargetType(item.Kind), item.ActualPath ?? item.Source, item.ValueName),
            Data = data,
        };
        try
        {
            return (await _journal.WriteAsync(entry)).Succeeded;
        }
#pragma warning disable CA1031 // A thrown write is the same stop condition as a returned error.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.LogError(e, "Requarantine: the journal cannot be written.");
            return false;
        }
    }

    private static Outcome Skip(string reason) => new(RemovalStatus.Skipped, reason);

    private sealed record Outcome(RemovalStatus Status, string? Reason = null, bool Stop = false);

    private sealed record Run(ForeignInstallIndex Index, SafetyContext Context, OwnershipResolver Resolver, QuarantineProgram Program,
        List<QuarantineItem> Restored, CancellationToken Token)
    {
        /// <summary>P-96: per marked folder, whether its proof still holds.</summary>
        public Dictionary<NormalizedPath, bool> Proven { get; } = [];

        public UnityClaims? Claims { get; set; }

        /// <summary>F-034: the startup sources moved by this run.</summary>
        public HashSet<string> MovedSources { get; } = new(StringComparer.Ordinal);
    }
}
