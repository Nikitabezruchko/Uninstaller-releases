using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Contents;
using Uninstaller.Core.Scanning.Providers;

namespace Uninstaller.Core.Removal;

internal sealed record Inspection(RemovalAction? Action, RemovalOutcome? Refusal,
    ImmutableArray<FindingTarget> Children = default, Dictionary<string, FileObjectIdentity>? Identities = null);

/// <summary>A subfolder of an element-wise folder, checked element by element: the one move of all of it (<paramref name="Action"/>),
/// or the elements which keep it from going whole.</summary>
internal sealed record SubtreeInspection(RemovalAction? Action, IReadOnlyList<FindingTarget> Refused);

/// <summary>One run, one fresh index. No filesystem or registry observations are cached across findings, except the declarations of
/// <see cref="UnityClaims"/> (read once per run). Folder lists are reused only inside one <see cref="InspectSubtree"/>.</summary>
internal sealed class RemovalContent(IFileSystem files, IRegistry registry, ISystemEnvironment environment,
    PathNormalizer normalizer, ISafetyGuard guard, ForeignInstallIndex index, IEnumerable<Finding> selected, ILogger log)
{
    private readonly FindingLookup _findings = new(selected);
    private readonly SafetyContext _context = new() { Index = index };
    private readonly OwnershipResolver _resolver = new(index, []);
    private readonly RegistryValuePathReader _paths = new(normalizer);
    private UnityClaims? _claims;

    /// <summary>"Stop" of the run: only the walks of a whole folder or key look at it - they change nothing.</summary>
    public CancellationToken Stop { get; init; }

    private bool _validationStopped;

    /// <summary>True once after "Stop" cut short the last look at a folder right before its move: the folder was not moved.</summary>
    public bool TakeValidationStopped()
    {
        var stopped = _validationStopped;
        _validationStopped = false;
        return stopped;
    }

    internal static bool Inside(FindingTarget target, FindingTarget parent) => (target, parent) switch
    {
        (FileSystemTarget f, FileSystemTarget { IsDirectory: true } p) => f.Path.IsDescendantOf(p.Path),
        (RegistryKeyTarget k, RegistryKeyTarget p) => k.Key.IsDescendantOf(p.Key),
        (RegistryValueTarget v, RegistryKeyTarget p) => v.Key == p.Key || v.Key.IsDescendantOf(p.Key),
        _ => false,
    };

    /// <summary><see cref="Inside"/> for any of many parents: the ancestors of the target are looked up, not every parent compared.</summary>
    internal static bool InsideAny(FindingTarget target, HashSet<FindingTarget> parents)
    {
        if (parents.Count == 0)
        {
            return false;
        }

        if (target is FileSystemTarget file)
        {
            for (var path = file.Path.Parent; path is not null; path = path.Parent)
            {
                if (parents.Contains(new FileSystemTarget(path, IsDirectory: true)))
                {
                    return true;
                }
            }
        }
        else
        {
            for (var key = target is RegistryKeyTarget k ? k.Key.Parent : (target as RegistryValueTarget)?.Key; key is not null; key = key.Parent)
            {
                if (parents.Contains(new RegistryKeyTarget(key)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// S-06 (safety E-1): the folders between the finding and an element of it are judged too, as the search judged them — a program
    /// installed after the search keeps its whole folder, not only the folder entry. A folder which is a finding itself is judged by
    /// its own evidence, and so is everything below it. Returns also the confidence the element inherits, as in the search.
    /// </summary>
    private (bool Conflicts, Confidence Inherited) FoldersAbove(Finding finding, FindingTarget element)
    {
        if (finding.Target is not FileSystemTarget { IsDirectory: true } root || element is not FileSystemTarget file
            || !file.Path.IsDescendantOf(root.Path))
        {
            return (false, finding.Confidence);
        }

        var folders = new Stack<FileSystemTarget>();
        for (var path = file.Path.Parent; path is not null && path.IsDescendantOf(root.Path); path = path.Parent)
        {
            folders.Push(new FileSystemTarget(path, IsDirectory: true));
        }

        var confidence = finding.Confidence;
        foreach (var folder in folders) // from the top
        {
            var found = _findings.Find(folder);
            if (found?.SkipReason is not null)
            {
                return (true, confidence);
            }

            var own = found is not null && ReferenceEquals(found.Owner, finding.Owner) ? found : null;
            if (own is not null && PlanBuilder.Covers(own))
            {
                confidence = own.Confidence;
            }

            var conflicts = _resolver.FindConflicts(folder, own?.Confidence ?? confidence, [], own?.Evidence);
            if (!conflicts.IsEmpty && !OwnedFolderContent.Exempts(_findings, finding.Owner, folder, conflicts))
            {
                return (true, confidence);
            }
        }

        return (false, confidence);
    }

    private static Inspection Skip(string code) => new(null, new(RemovalStatus.Skipped, code));
    private static Inspection Absent => new(null, new(RemovalStatus.AlreadyAbsent));

    /// <summary>What the fresh read of an allowed target showed; the ownership checks that follow are the same for every kind.</summary>
    private sealed record Observed(QuarantineItemKind Kind, IReadOnlyList<NormalizedPath> References, long Size = 0, RegistrySnapshot? Snapshot = null);

    /// <summary>
    /// The last look before the change (S-14): the guard, the object as it is now, its owner and conflicts, its contents. Every step may
    /// refuse, the order matters: the first refusal is the answer.
    /// </summary>
    /// <param name="subtree">A folder which goes with all its contents (<see cref="InspectSubtree"/>): it is not asked to be empty.</param>
    /// <param name="context">The guard context of the element checks of one subtree; null - the context of the run, all read afresh.</param>
    public Inspection Inspect(Finding finding, FindingTarget target, bool child, FileObjectIdentity? expected = null, bool subtree = false,
        SafetyContext? context = null)
    {
        var before = Identity(target as FileSystemTarget, out var failed);
        var verdict = guard.Recheck(target, context ?? _context);
        if (!verdict.IsAllowed)
        {
            return RefusedByGuard(finding, target, child, verdict, before);
        }

        if (verdict.Target is not { } allowed || target != allowed
            || ViewOf(target) != ViewOf(allowed))
        {
            return Skip("S-19");
        }

        if (failed)
        {
            return Skip("CheckFailed");
        }

        // P-100, P-104, S-14: a saves folder or settings key that a program which stays declares, judged again - it may be new.
        _claims ??= new UnityClaims(index, [], environment, files, normalizer, log, CancellationToken.None);
        // Unreadable declaration: what was ticked by itself stays; a Low row was chosen by hand.
        if (_claims.Claims(allowed) || (finding.Confidence > Confidence.Low && _claims.IsUnknown(allowed)))
        {
            return Skip("S-06");
        }

        // P-96, S-14: the folder of the program's AppUserModelID is judged again - a program or a shortcut that appeared since keeps it.
        var mark = AppUserModelMark(finding, out var claimed);
        if (claimed)
        {
            return Skip("S-06");
        }

        var mode = child ? ContentMode.IfEmpty : finding.Contents?.Mode;
        var (refusal, observed) = allowed switch
        {
            FileSystemTarget file => FileCheck(finding, file, verdict, subtree || mode == ContentMode.Whole, before, expected),
            AssociationResetTarget reset => ResetCheck(finding, reset),
            RegistryKeyTarget key => KeyCheck(finding, key.Key, verdict, child),
            RegistryValueTarget value => ValueCheck(finding, value, verdict, child),
            _ => (null, new Observed(QuarantineItemKind.Unknown, [])),
        };
        if (refusal is not null)
        {
            return refusal;
        }

        var (foreignAbove, confidence) = FoldersAbove(finding, allowed);
        var conflicts = _resolver.FindConflicts(allowed, confidence, observed!.References, allowed == finding.Target ? finding.Evidence : null);
        if (foreignAbove || (!conflicts.IsEmpty && !OwnedFolderContent.Exempts(_findings, finding.Owner, allowed, conflicts)))
        {
            return Skip("S-06");
        }

        var action = new RemovalAction(finding, allowed, before, observed.Kind, observed.Size) { ItemData = mark };
        if (allowed is ServiceTarget or ScheduledTaskTarget or FirewallRuleTarget)
        {
            // F-050/F-051/F-052: a service, a task or a firewall rule is read and checked by its handler on EVERY fresh read (S-03, S-05, S-06, S-14); it gets the fresh index.
            var itemKind = allowed switch
            {
                ServiceTarget => QuarantineItemKind.Service,
                ScheduledTaskTarget => QuarantineItemKind.ScheduledTask,
                _ => QuarantineItemKind.FirewallRule,
            };
            return new(action with { Kind = itemKind, Services = new(index, _resolver, IsShared), SizeBytes = finding.SizeBytes ?? 0 }, null);
        }

        if (subtree && observed.Kind == QuarantineItemKind.Directory)
        {
            return new(action, null);
        }

        if (allowed is RegistryValueTarget layer && SharedRegistryLocations.Classify(layer.Key) == SharedLocation.CompatibilityLayers)
        {
            var exe = SharedRegistryLocations.PathFromName(layer.Key, layer.ValueName, normalizer);
            return new(action with { ValidateSnapshot = current => observed.Snapshot!.ContentEquals(current)
                && ScanChecks.CompatibilityExeAbsent(files, environment, exe, log) }, null);
        }

        return observed.Kind is QuarantineItemKind.Directory or QuarantineItemKind.RegistryKey
            ? ContentsCheck(finding, action, mode, child)
            : new(action with { ValidateSnapshot = observed.Snapshot is null ? null : observed.Snapshot.ContentEquals }, null);
    }

    private readonly Dictionary<Finding, (IReadOnlyDictionary<string, string>? Mark, bool Claimed)> _appUserModel =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>The data for "remove again" of a finding proven by an AppUserModelID; <paramref name="claimed"/> - somebody else
    /// may use the folder now. Read once per finding and run.</summary>
    private IReadOnlyDictionary<string, string>? AppUserModelMark(Finding finding, out bool claimed)
    {
        claimed = false;
        if (finding.Target is not FileSystemTarget { IsDirectory: true } folder
            || !finding.Evidence.Any(e => e.Kind == EvidenceKind.AppUserModelIdFolder))
        {
            return null;
        }

        if (!_appUserModel.TryGetValue(finding, out var known))
        {
            // Every condition of the search again, on the index of this run.
            var partial = new PartialNameRule(index);
            var exe = finding.Evidence.Where(e => e.Kind == EvidenceKind.AppUserModelIdFolder)
                .Select(e => e.Data.TryGetValue(EvidenceDataKeys.ShortcutTarget, out var target) ? PathNormalizer.RestorePath(target) : null)
                .OfType<NormalizedPath>()
                .FirstOrDefault(e => AppUserModelFolder.Holds(index, finding.Owner, e, folder.Path, partial, environment, files, normalizer, log));
            var roots = index.GetTargetRoots(finding.Owner).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToList();
            known = exe is null ? (null, true)
                : (AppUserModelFolder.Mark(new(folder.Path, roots, exe, finding.Owner.Anchors.Name.CleanPublisher)), false);
            _appUserModel[finding] = known;
        }

        claimed = known.Claimed;
        return known.Mark;
    }

    private bool IsShared(NormalizedPath file) => guard.FindSharedUse(file, _context, isRecheck: true) is not null;

    /// <summary>The guard said no. Only a folder that holds the folder of another program may still go element by element, as the search planned it.</summary>
    private Inspection RefusedByGuard(Finding finding, FindingTarget target, bool child, SafetyVerdict verdict, FileObjectIdentity? before)
    {
        var rule = verdict.Rule ?? SafetyRuleId.S19;
        log.LogRejection(new SafetyRejection(rule, SafetyStage.Recheck, FindingAssembler.Describe(target), null,
            finding.Owner.Program.Value, verdict.Programs.IsDefaultOrEmpty ? null : string.Join(",", verdict.Programs)));
        if (!child && verdict is { Rule: SafetyRuleId.S05, Reason: SafetyReason.ContainsOtherProgramRoot }
            && finding.Contents is { Mode: ContentMode.ElementWise, Included.IsDefault: false } plan
            && plan.Excluded.Any(e => e.Reason is ExclusionReason.ProgramRoot or ExclusionReason.OtherTarget)
            && before is not null && target is FileSystemTarget { IsDirectory: true } folder
            && files.GetQuarantineSource(folder.Path.Value) is { IsDirectory: true, IsReparsePoint: false }
            && before == files.GetQuarantineSourceIdentity(folder.Path.Value)
            && VolumePolicy.Resolve(environment, folder.Path.RootValue) is not null && PlanBuilder.Covers(finding))
        {
            return Skip(rule.ToCode()) with { Children = plan.Included };
        }

        return Skip(verdict.Reason == SafetyReason.UnsupportedVolume ? "UnsupportedVolume" : rule.ToCode());
    }

    private (Inspection? Refusal, Observed? Observed) FileCheck(Finding finding, FileSystemTarget file, SafetyVerdict verdict, bool whole,
        FileObjectIdentity? before, FileObjectIdentity? expected)
    {
        var entry = files.GetQuarantineSource(file.Path.Value);
        if (Identity(file, out var failed) != before || failed || (expected is not null && expected != before))
        {
            return (Skip(failed ? "CheckFailed" : "ObjectChanged"), null);
        }

        if (entry is null && before is null)
        {
            return (Absent, null);
        }

        if (entry is null || before is null || entry.IsDirectory != file.IsDirectory
            || entry.IsReparsePoint != (verdict.TargetLink == TargetLinkKind.ReparsePoint))
        {
            return (Skip("ObjectChanged"), null);
        }

        if (VolumePolicy.Resolve(environment, file.Path.RootValue) is null)
        {
            return (Skip("UnsupportedVolume"), null);
        }

        if (index.GetOwners(file.Path).Programs.Any(p => p.Target is not null && p.Target != finding.Owner)
            || (whole && file.IsDirectory && index.GetProgramsWithRootsBelow(file.Path).Any(p => p.Target != finding.Owner)))
        {
            return (Skip("S-05"), null);
        }

        // F-035 FR-6: a shortcut is re-read; it must still point at the same own file.
        IReadOnlyList<NormalizedPath> references = [];
        if (finding.Evidence.Any(e => e.Kind == EvidenceKind.ShortcutTargetsProgramFile))
        {
            var (refusal, shortcutTarget) = ShortcutCheck(finding, file, entry);
            if (refusal is not null)
            {
                return (refusal, null);
            }

            references = [shortcutTarget!];
        }

        var kind = entry.IsReparsePoint ? QuarantineItemKind.Link : file.IsDirectory ? QuarantineItemKind.Directory : QuarantineItemKind.File;
        return (null, new(kind, references, kind == QuarantineItemKind.File ? entry.Length : 0));
    }

    /// <summary>The key exists and is no link (S-04); null = it may be looked at further.</summary>
    private Inspection? KeyRefusal(RegistryPath key, SafetyVerdict verdict)
    {
        var info = registry.GetKeyInfo(key.Hive, RegistryView.Registry64, key.PhysicalSubKey);
        return info is null ? Absent
            : info.IsLink || verdict.TargetLink != TargetLinkKind.None ? Skip("S-04")
            : null;
    }

    // F-036 FR-2: below Classes only a ProgID tree and the value of a command are ever legal (the guard allows more).
    // A NEW source below Classes (COM, Applications...) must extend ClassesRole and these checks, or it gets Skipped S-16 (R1-7).
    private static ClassesRole RoleOf(RegistryPath key, bool child) => child ? ClassesRole.Outside : AssociationLocations.RoleOf(key);

    private (Inspection? Refusal, Observed? Observed) KeyCheck(Finding finding, RegistryPath key, SafetyVerdict verdict, bool child)
    {
        if (KeyRefusal(key, verdict) is { } unusable)
        {
            return (unusable, null);
        }

        var role = RoleOf(key, child);
        if (role is ClassesRole.Outside or ClassesRole.Exempt)
        {
            return (null, new(QuarantineItemKind.RegistryKey, []));
        }

        var (refusal, references) = ProgIdTreeCheck(finding, key, role);
        return refusal is not null ? (refusal, null) : (null, new(QuarantineItemKind.RegistryKey, references!));
    }

    private (Inspection? Refusal, Observed? Observed) ValueCheck(Finding finding, RegistryValueTarget value, SafetyVerdict verdict, bool child)
    {
        var key = value.Key;
        if (KeyRefusal(key, verdict) is { } unusable)
        {
            return (unusable, null);
        }

        var (snapshot, failure) = RegistrySnapshotReader.ReadValue(registry, key.Hive, key.PhysicalSubKey, value.ValueName);
        if (failure is not null)
        {
            return (RegistryError(failure), null);
        }

        var bytes = snapshot!.Keys[0].Values[0].Value;
        if (!child && AssociationLocations.IsOpenWithList(key))
        {
            var (refused, own) = OpenWithCheck(finding, value);
            return refused is not null ? (refused, null) : (null, new(QuarantineItemKind.RegistryValue, own!, Snapshot: snapshot));
        }

        var location = SharedRegistryLocations.Classify(key);

        // F-031 FR-3: a SharedDLLs counter goes only AFTER its file (the executor orders it last) and only when the
        // file is gone and the registration is still the sole, own one. Otherwise the counter stays (S-09).
        if (location == SharedLocation.SharedDlls && SharedDllRefusal(value, bytes) is { } shared)
        {
            return (shared, null);
        }

        var data = DataPaths(key, value.ValueName, bytes);
        var named = SharedRegistryLocations.PathFromName(key, value.ValueName, normalizer);
        if (location == SharedLocation.CompatibilityLayers
            && (RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()) is not RegistryStringValue
                || !ScanChecks.CompatibilityExeAbsent(files, environment, named, log)))
        {
            return (Skip("S-08"), null);
        }

        IReadOnlyList<NormalizedPath> references = named is null ? data : [.. data, named];
        if (StartupLocations.IsRunKey(key))
        {
            // S-06 (F-034): the files named in the ARGUMENTS also go to the conflict check; ownership stays with the exe only.
            references = [.. references, .. StartupLocations.ArgumentPathsOf(RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()), normalizer)];
        }

        var role = RoleOf(key, child);
        if (role is not (ClassesRole.Outside or ClassesRole.Exempt))
        {
            // F-036 FR-2: the default value of an own command of a verb, nothing else below Classes.
            var (refusal, commandReferences) = CommandValueCheck(finding, key, value, role);
            if (refusal is not null)
            {
                return (refusal, null);
            }

            references = commandReferences!;
        }
        else if (StartupLocations.MarkKindOf(key) is { } markKind)
        {
            // F-034 FR-4: a StartupApproved mark goes only as the pair of a source that is gone now (the executor adds: this run
            // moved it); the mark must be unchanged. Its own exe stays in the S-06 references.
            var (refusal, markExe) = MarkCheck(finding, key, value, bytes, markKind);
            if (refusal is not null)
            {
                return (refusal, null);
            }

            references = [markExe!];
        }
        else if (location != SharedLocation.None || ProtectedRegistryKeys.IsProtectedKey(key)
            || (!child && finding.Evidence.Any(IsReference)))
        {
            if (!finding.Evidence.Any(e => e.Program == finding.Owner.Program && IsReference(e)
                && (location != SharedLocation.CompatibilityLayers
                    || (e.Data.TryGetValue(EvidenceDataKeys.Binding, out var binding) && binding == EvidenceDataKeys.BindingName))
                && (!e.Data.TryGetValue(EvidenceDataKeys.ValueName, out var name)
                    || value.ValueName.Equals(name, StringComparison.OrdinalIgnoreCase))
                && Holds(finding.Owner, e, data, named)))
            {
                return (Skip("S-08"), null);
            }
        }

        // F-031 FR-2: "Path" goes only beside a still-confirmed own exe of the same App Paths entry.
        return SharedRegistryLocations.IsAppPathsPath(key, value.ValueName) && !MainStillOwn(finding.Owner, key)
            ? (Skip("ObjectChanged"), null)
            : (null, new(QuarantineItemKind.RegistryValue, references, Snapshot: snapshot));
    }

    /// <summary>S-10: a folder or a key goes whole, element by element or only when empty, as the search planned it; each is checked again now.</summary>
    private Inspection ContentsCheck(Finding finding, RemovalAction action, ContentMode? mode, bool child)
    {
        if (mode is null || (mode != ContentMode.IfEmpty && !PlanBuilder.Covers(finding)))
        {
            return Skip("S-10");
        }

        var key = (action.Target as RegistryKeyTarget)?.Key;
        if (!child && !PublisherStillAlone(finding, action.Target))
        {
            return Skip("S-10");
        }

        if (mode == ContentMode.ElementWise)
        {
            if (key is not null && !ReferencesStillValid(finding, key, null))
            {
                return Skip("ObjectChanged");
            }

            var included = finding.Contents!.Included;
            return included.IsDefault ? Skip("S-10") : new(action, null, included);
        }

        var whole = mode == ContentMode.Whole;
        if (whole && !child && action.Target == finding.Target && finding.Contents!.TakesEverything
            && TempFolder.Applies(finding, environment, normalizer))
        {
            return TempWhole(finding, action);
        }

        if (!whole && !Empty(action.Target))
        {
            return Skip("NotEmpty");
        }

        if (key is not null)
        {
            var (snapshot, failure) = RegistrySnapshotReader.ReadKey(registry, key.Hive, key.PhysicalSubKey);
            if (failure is not null)
            {
                return RegistryError(failure);
            }

            if (!whole && (snapshot!.Keys.Count != 1 || snapshot.Keys[0].Values.Count != 0))
            {
                return Skip("NotEmpty");
            }

            if (!child && !ReferencesStillValid(finding, key, snapshot))
            {
                return Skip("ObjectChanged");
            }

            action = action with { ValidateSnapshot = snapshot!.ContentEquals };
        }

        return whole ? Whole(action) : new(action, null);
    }

    /// <summary>BUG-049-03, S-14: the one look at a folder of %TEMP% before its one move - no element of it is judged on its own.</summary>
    private Inspection TempWhole(Finding finding, RemovalAction action)
    {
        var check = CheckTemp(finding, ((FileSystemTarget)action.Target).Path);
        return check.IsClean
            ? new(action with { SizeBytes = check.Size, Elements = check.Elements, TempWhole = true, ValidateTree = NotStopped }, null, [])
            : KeptBy(check);
    }

    private static Inspection KeptBy(TempCheck check) => Skip(check.Kept.Values.Order(StringComparer.Ordinal).First());

    private TempCheck CheckTemp(Finding finding, NormalizedPath folder) => TempFolder.Check(folder, finding.Owner, index, guard, _context,
        isRecheck: true, normalizer, registry, files, files.ListQuarantineSource, log, Stop);

    /// <summary>
    /// BUG-049-03: one part of a folder of %TEMP% which could not move as a whole (something in use). The same rule as for the
    /// whole of it: a subfolder is checked as the folder was, a file or a link is only identified - the folder around it was
    /// checked just now. <paramref name="emptied"/>: the folder itself after its parts; its move then takes it only when empty.
    /// </summary>
    public Inspection TempPart(Finding finding, FileSystemTarget target, bool emptied = false, FileObjectIdentity? expected = null)
    {
        var identity = Identity(target, out var failed);
        var entry = failed ? null : files.GetQuarantineSource(target.Path.Value);
        if (failed || (entry is null) != (identity is null))
        {
            return Skip("CheckFailed");
        }

        if (entry is null)
        {
            return Absent;
        }

        if (entry.IsDirectory != target.IsDirectory || (expected is not null && expected != identity))
        {
            return Skip("ObjectChanged");
        }

        var kind = entry.IsReparsePoint ? QuarantineItemKind.Link : entry.IsDirectory ? QuarantineItemKind.Directory : QuarantineItemKind.File;
        var action = new RemovalAction(finding, target, identity, kind, kind == QuarantineItemKind.File ? entry.Length : 0) { TempWhole = true };
        // S-09: the parts of a big folder take a while - a counter may have grown since it was checked.
        if (kind == QuarantineItemKind.File && IsShared(target.Path))
        {
            return Skip("S-09");
        }

        if (kind != QuarantineItemKind.Directory || emptied)
        {
            return new(action, null);
        }

        var check = CheckTemp(finding, target.Path);
        return check.IsClean ? new(action with { SizeBytes = check.Size, Elements = check.Elements, ValidateTree = NotStopped }, null) : KeptBy(check);
    }

    /// <summary>The last look before the move of a folder of %TEMP%: only "Stop" - the folder was checked right before.</summary>
    private bool NotStopped()
    {
        _validationStopped = Stop.IsCancellationRequested;
        return !_validationStopped;
    }

    public NormalizedPath? Normalize(string path) => normalizer.Normalize(path, PathInputKind.Literal).Value;

    /// <summary>P-93, S-14: a publisher folder / key taken with its contents for the publisher's name alone is judged again as the
    /// search judged it, on the fresh index — a program that appeared since keeps it. Every other finding: true.</summary>
    private bool PublisherStillAlone(Finding finding, FindingTarget target)
    {
        var covering = finding.Evidence.Where(e => e.CoversContents).ToList();
        if (covering.Count == 0 || covering.Any(e => e.Kind != EvidenceKind.ExactPublisherName))
        {
            return true;
        }

        var children = PublisherPlaces.Children(finding.Owner.Anchors.Name, environment, files, registry, normalizer, log);
        return new PartialNameRule(index).PublisherIsAlone(finding.Owner, (target as FileSystemTarget)?.Path, children);
    }

    private static RegistryView? ViewOf(FindingTarget target) =>
        KeyOf(target)?.OriginalView ?? (target as AssociationResetTarget)?.ExtensionKey.OriginalView;

    private static Evidence? Proof(Finding finding, string? progId = null) =>
        finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.AssociationHandler && e.Program == finding.Owner.Program
            && (progId is null || (e.Data.TryGetValue(EvidenceDataKeys.ProgId, out var expected) && progId.Equals(expected, StringComparison.OrdinalIgnoreCase))));

    /// <summary>F-036 FR-3/FR-4/FR-5: the reset of the default value of a Classes extension key. FileExts is protected by Windows; the
    /// value is read afresh and must still be the expected ProgID; that ProgID must still be own (a unique name, a direct command of an
    /// own exe, no key of the same name in the other scope); the extension must not have a handler in the other scope either.</summary>
    private (Inspection? Refusal, Observed? Observed) ResetCheck(Finding finding, AssociationResetTarget reset)
    {
        var key = reset.ExtensionKey;
        if (AssociationLocations.IsFileExtsExtension(key))
        {
            return (Skip("ProtectedChoice"), null);
        }

        if (!AssociationLocations.IsClassesExtension(key) || key.Parent is not { } container || Proof(finding, reset.ProgId) is not { } proof)
        {
            return (Skip("S-16"), null);
        }

        try
        {
            var info = registry.GetKeyInfo(key.Hive, RegistryView.Registry64, key.PhysicalSubKey);
            if (info is null)
            {
                return (Absent, null);
            }

            if (info.IsLink)
            {
                return (Skip("S-04"), null);
            }

            var (snapshot, failure) = RegistrySnapshotReader.ReadValue(registry, key.Hive, key.PhysicalSubKey, string.Empty);
            if (failure is not null)
            {
                return (RegistryError(failure), null);
            }

            var stored = snapshot!.Keys[0].Values[0].Value;
            if (RegistryValueCodec.Decode(stored.TypeCode, stored.Data.AsSpan()) is not RegistryStringValue { Value: { } text }
                || !text.Trim().Equals(reset.ProgId, StringComparison.OrdinalIgnoreCase))
            {
                return (Skip("ObjectChanged"), null);
            }

            var other = key.Hive == RegistryHive.CurrentUser ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var otherKey = $@"{AssociationLocations.Containers(other)[container.Segments.Count > 2 ? 1 : 0]}\{key.Name}";
            if (registry.GetValue(other, RegistryView.Registry64, otherKey, string.Empty) is not null)
            {
                return (Skip("ObjectChanged"), null);
            }

            var (refusal, references) = proof.Data.ContainsKey(EvidenceDataKeys.RemovedProgId)
                ? RemovedProgId(finding, proof, reset.ProgId)
                : OwnProgId(finding, proof, key.Hive, container.PhysicalSubKey, reset.ProgId);
            return refusal is not null ? (refusal, null) : (null, new(QuarantineItemKind.RegistryValue, references!, Snapshot: snapshot));
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Removal: the association {Key} cannot be re-checked ({Kind}); skipped.", key, e.Kind);
            return (Skip("CheckFailed"), null);
        }
    }

    /// <summary>F-036 FR-3a: the ProgID is STILL gone everywhere, its name is still the program's and the exe of the chain still binds
    /// to it. Anything came back — the reset is skipped.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) RemovedProgId(Finding finding, Evidence proof, string progId)
    {
        var exeText = proof.Data.TryGetValue(EvidenceDataKeys.Exe, out var own) ? own
            : proof.Data.TryGetValue(EvidenceDataKeys.ReferencedPaths, out var inside) ? inside : null;
        return exeText is not null && AssociationLocations.TreeName(index, finding.Owner, progId)
            && AssociationLocations.ProgIdGone(registry, progId)
            && normalizer.Normalize(exeText, PathInputKind.Literal) is { IsSuccess: true } exe
            && ShortcutBinding.Binds(index, finding.Owner, exe.Value)
                ? (null, (IReadOnlyList<NormalizedPath>)[exe.Value])
                : (Skip("ObjectChanged"), null);
    }

    /// <summary>F-036 FR-1/FR-2/FR-4: a ProgID key as a whole tree — only the direct child of Classes with the own handler proof and
    /// while NO extension is bound to it any more (an incomplete reading keeps it). Any other key below Classes is refused.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) ProgIdTreeCheck(Finding finding, RegistryPath key, ClassesRole role)
    {
        if (role != ClassesRole.ProgId || key.Parent is not { } container || Proof(finding) is not { } proof)
        {
            return (Skip("S-16"), null);
        }

        try
        {
            // Only the alias evidence of a KEY names a ProgID (a whole own tree never does).
            var (refusal, references) = proof.Data.TryGetValue(EvidenceDataKeys.ProgId, out var current)
                ? Alias(finding, proof, key, container.PhysicalSubKey, current)
                : OwnProgId(finding, proof, key.Hive, container.PhysicalSubKey, key.Name);
            if (refusal is not null)
            {
                return (refusal, null);
            }

            // FR-2: a verb added after the search (a foreign or unknown handler) keeps the whole tree. An alias has no verbs
            // (its exact shape was checked above).
            IReadOnlyList<NormalizedPath>? verbs = current is not null ? []
                : AssociationLocations.OwnVerbPaths(registry, files, normalizer, index, finding.Owner, key.Hive, key.PhysicalSubKey);
            if (verbs is null || !AssociationLocations.OwnContent(registry, normalizer, index, finding.Owner, key.Hive, key.PhysicalSubKey))
            {
                return (Skip("ObjectChanged"), null);
            }

            return AssociationLocations.BindingsRemain(registry, key.Name)
                ? (Skip("BindingRemains"), null)
                : (null, (IReadOnlyList<NormalizedPath>)[.. references!, .. verbs]);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Removal: the ProgID {Key} cannot be re-checked ({Kind}); skipped.", key, e.Kind);
            return (Skip("CheckFailed"), null);
        }
    }

    /// <summary>BUG-036-05: the URL scheme still only points at the same ProgID, has no namesake in the other scope, and that ProgID
    /// is still own — or is gone everywhere (this run may have removed it first) while its exe still binds to the program.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) Alias(Finding finding, Evidence proof, RegistryPath key,
        string container, string current)
    {
        var other = key.Hive == RegistryHive.CurrentUser ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var otherContainer = AssociationLocations.Containers(other)[container.EndsWith("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 1 : 0];
        var currentKey = $@"{container}\{current}";
        if (!current.Equals(AssociationLocations.AliasedProgId(registry, key.Hive, key.PhysicalSubKey), StringComparison.OrdinalIgnoreCase)
            || !AssociationLocations.TreeName(index, finding.Owner, key.Name)
            || registry.GetKeyInfo(other, RegistryView.Registry64, $@"{otherContainer}\{key.Name}") is not null)
        {
            return (Skip("ObjectChanged"), null);
        }

        if (AssociationLocations.ProgIdGone(registry, current))
        {
            return RemovedProgId(finding, proof, current);
        }

        var own = OwnProgId(finding, proof, key.Hive, container, current);
        return own.Refusal is not null
            || (AssociationLocations.OwnContent(registry, normalizer, index, finding.Owner, key.Hive, currentKey)
                && AssociationLocations.OwnVerbPaths(registry, files, normalizer, index, finding.Owner, key.Hive, currentKey) is not null)
                ? own
                : (Skip("ObjectChanged"), null);
    }

    /// <summary>F-036 FR-2: the default value of a command key (a ProgID's verb or SystemFileAssociations) — only that value and only
    /// while it is still the direct command of the own exe of the evidence. A value of any other key below Classes is refused.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) CommandValueCheck(Finding finding, RegistryPath key,
        RegistryValueTarget value, ClassesRole role)
    {
        if (role != ClassesRole.Command || value.ValueName.Length != 0 || Proof(finding) is not { } proof)
        {
            return (Skip("S-16"), null);
        }

        try
        {
            return OwnCommand(finding, proof, key.Hive, key.PhysicalSubKey);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Removal: the command {Key} cannot be re-checked ({Kind}); skipped.", key, e.Kind);
            return (Skip("CheckFailed"), null);
        }
    }

    /// <summary>The ProgID is still own: a unique name (F-010), no key of the same name in the other scope (the merged view would be
    /// ambiguous), a real key, and a direct open command of the own exe of the evidence.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) OwnProgId(Finding finding, Evidence proof, RegistryHive hive,
        string container, string progId)
    {
        if (!AssociationLocations.IsProgIdName(progId) || !AssociationLocations.TreeName(index, finding.Owner, progId))
        {
            return (Skip("ObjectChanged"), null);
        }

        var other = hive == RegistryHive.CurrentUser ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var otherContainer = AssociationLocations.Containers(other)[container.EndsWith("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 1 : 0];
        if (registry.GetKeyInfo(other, RegistryView.Registry64, $@"{otherContainer}\{progId}") is not null)
        {
            return (Skip("ObjectChanged"), null);
        }

        var info = registry.GetKeyInfo(hive, RegistryView.Registry64, $@"{container}\{progId}");
        if (info is null)
        {
            return (Skip("ObjectChanged"), null);
        }

        return info.IsLink ? (Skip("S-04"), null) : OwnCommand(finding, proof, hive, $@"{container}\{progId}\shell\open\command");
    }

    /// <summary>P-93: an entry of an "open with" list goes only while the ProgID it names (the value name) is still there and still
    /// own — every key of that name, with the same checks as the removal of its tree.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) OpenWithCheck(Finding finding, RegistryValueTarget value)
    {
        var progId = value.ValueName;
        if (!AssociationLocations.IsProgIdName(progId) || Proof(finding, progId) is not { } proof
            || !proof.Data.ContainsKey(EvidenceDataKeys.ProgId))
        {
            return (Skip("S-16"), null);
        }

        try
        {
            var references = new List<NormalizedPath>();
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (var container in AssociationLocations.Containers(hive))
                {
                    var key = $@"{container}\{progId}";
                    if (registry.GetKeyInfo(hive, RegistryView.Registry64, key) is null)
                    {
                        continue;
                    }

                    var (refusal, command) = OwnProgId(finding, proof, hive, container, progId);
                    if (refusal is not null)
                    {
                        return (refusal, null);
                    }

                    if (!AssociationLocations.OwnContent(registry, normalizer, index, finding.Owner, hive, key)
                        || AssociationLocations.OwnVerbPaths(registry, files, normalizer, index, finding.Owner, hive, key) is not { } verbs)
                    {
                        return (Skip("ObjectChanged"), null);
                    }

                    references.AddRange([.. command!, .. verbs]);
                }
            }

            return references.Count == 0 ? (Skip("ObjectChanged"), null) : (null, references);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Removal: the \"open with\" entry {ProgId} cannot be re-checked ({Kind}); skipped.", progId, e.Kind);
            return (Skip("CheckFailed"), null);
        }
    }

    /// <summary>The default value of <paramref name="commandKey"/>, read afresh, is a direct command (ONE unambiguous exe) and that exe
    /// is the one of the evidence (own) or lies strictly in the Full root of the evidence. Its paths go to the S-06 check.</summary>
    private (Inspection? Refusal, IReadOnlyList<NormalizedPath>? References) OwnCommand(Finding finding, Evidence proof, RegistryHive hive, string commandKey)
    {
        var owner = finding.Owner;
        var raw = registry.GetValue(hive, RegistryView.Registry64, commandKey, string.Empty);
        if (StartupLocations.ParseCommand(raw, normalizer, files)?.Exe is not { } exe)
        {
            return (Skip("ObjectChanged"), null);
        }

        var holds = proof.Data.TryGetValue(EvidenceDataKeys.Exe, out var expectedExe)
            ? exe.Value.Equals(expectedExe, StringComparison.OrdinalIgnoreCase) && owner.Anchors.Executables.Contains(exe)
            : proof.Data.TryGetValue(EvidenceDataKeys.Root, out var expectedRoot)
                && index.GetTargetRoots(owner).Any(r => r.Trust == RootTrust.Full
                    && r.Root.Path.Value.Equals(expectedRoot, StringComparison.OrdinalIgnoreCase) && exe.IsDescendantOf(r.Root.Path));
        return holds && ShortcutBinding.Binds(index, owner, exe)
            ? (null, (IReadOnlyList<NormalizedPath>)[exe, .. StartupLocations.ArgumentPathsOf(raw, normalizer, files)])
            : (Skip("ObjectChanged"), null);
    }

    /// <summary>F-035 FR-6: a regular small file whose stored target, read afresh, is the one found earlier and still the own exe or
    /// a file inside the own Full root, not a directory or a link. Redirected, unreadable or changed — the shortcut is skipped.</summary>
    private (Inspection? Refusal, NormalizedPath? Target) ShortcutCheck(Finding finding, FileSystemTarget file, FileSystemEntry entry)
    {
        var owner = finding.Owner;
        if (file.IsDirectory || entry.IsDirectory || entry.IsReparsePoint || entry.Length > ShortcutFile.MaxLength)
        {
            return (Skip("ObjectChanged"), null);
        }

        var proof = finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.ShortcutTargetsProgramFile && e.Program == owner.Program
            && e.Data.ContainsKey(EvidenceDataKeys.ShortcutTarget));
        if (proof is null)
        {
            return (Skip("ObjectChanged"), null);
        }

        try
        {
            var current = ShortcutFile.ReadTarget(files.ReadAllBytes(file.Path.Value)) is { } stored
                ? normalizer.Normalize(stored, PathInputKind.Literal).Value
                : null;
            if (current is null || !current.Value.Equals(proof.Data[EvidenceDataKeys.ShortcutTarget], StringComparison.OrdinalIgnoreCase)
                || !ShortcutBinding.Binds(index, owner, current)
                || files.GetQuarantineSource(current.Value) is { } target && (target.IsDirectory || target.IsReparsePoint))
            {
                return (Skip("ObjectChanged"), null);
            }

            return (null, current);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Removal: shortcut {Path} cannot be re-read ({Kind}); skipped.", file.Path, e.Kind);
            return (Skip("CheckFailed"), null);
        }
    }

    private static bool IsReference(Evidence evidence) =>
        evidence.Kind is EvidenceKind.ValueReferencesInstallRoot or EvidenceKind.ValueReferencesProgramExe;

    private ImmutableArray<NormalizedPath> PathsOf(RegistryValueBytes value) =>
        _paths.Read(RegistryValueCodec.Decode(value.TypeCode, value.Data.AsSpan()));

    /// <summary>The paths of the value DATA: the directories of an App Paths "Path", otherwise as in F-030.</summary>
    private ImmutableArray<NormalizedPath> DataPaths(RegistryPath key, string valueName, RegistryValueBytes bytes) =>
        SharedRegistryLocations.IsAppPathsPath(key, valueName)
            ? SharedRegistryLocations.DirectoriesOf(RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()), normalizer) is { } list ? list : []
            : StartupLocations.IsRunKey(key)
                ? StartupLocations.ExecutableOf(RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()), normalizer) is { } exe ? [exe] : []
                : PathsOf(bytes);

    /// <summary>F-034 FR-4/FR-7: the mark is the evidence's own, still unchanged and its source is gone from the place it was found
    /// (a new source of the same name keeps the mark). The place is derived again from the scope, not trusted from the data.</summary>
    private (Inspection? Refusal, NormalizedPath? Exe) MarkCheck(Finding finding, RegistryPath key, RegistryValueTarget value,
        RegistryValueBytes bytes, StartupMarkKind kind)
    {
        var proof = finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.StartupMark && e.Program == finding.Owner.Program);
        if (proof is null
            || !proof.Data.TryGetValue(EvidenceDataKeys.ValueName, out var name) || !value.ValueName.Equals(name, StringComparison.OrdinalIgnoreCase)
            || !proof.Data.TryGetValue(EvidenceDataKeys.SourceLocation, out var location)
            || !proof.Data.TryGetValue(EvidenceDataKeys.MarkBytes, out var marked)
            || !proof.Data.TryGetValue(EvidenceDataKeys.Exe, out var exeText))
        {
            return (Skip("S-08"), null);
        }

        if (!StartupLocations.IsMark(bytes) || !StartupLocations.Hex(bytes).Equals(marked, StringComparison.Ordinal)
            || normalizer.Normalize(exeText, PathInputKind.Literal).Value is not { } exe)
        {
            return (Skip("ObjectChanged"), null);
        }

        if (kind == StartupMarkKind.StartupFolder)
        {
            if (environment.GetKnownFolder(StartupLocations.StartupFolderOf(key.Hive)) is not { } folder
                || normalizer.Normalize($@"{folder.TrimEnd('\\')}\{value.ValueName}", PathInputKind.Literal).Value is not { } source)
            {
                return (Skip("CheckFailed"), null);
            }

            if (!source.Value.Equals(location, StringComparison.OrdinalIgnoreCase))
            {
                return (Skip("ObjectChanged"), null);
            }

            return files.GetQuarantineSource(source.Value) is null ? (null, exe) : (Skip("SourceKept"), null);
        }

        var sourceKey = StartupLocations.SourceKeyOf(key.Hive, kind)!;
        if (!sourceKey.Equals(location, StringComparison.OrdinalIgnoreCase))
        {
            return (Skip("ObjectChanged"), null);
        }

        return registry.GetValueBytes(key.Hive, RegistryView.Registry64, sourceKey, value.ValueName) is null ? (null, exe) : (Skip("SourceKept"), null);
    }

    /// <summary>F-031 FR-5/FR-7: the evidence still holds. By the value data (F-030), by the value NAME (SharedDLLs, MuiCache,
    /// Compatibility Assistant) or,
    /// for App Paths "Path", for EVERY directory of the list.</summary>
    private bool Holds(RemovalTarget owner, Evidence evidence, IReadOnlyList<NormalizedPath> data, NormalizedPath? named)
    {
        evidence.Data.TryGetValue(EvidenceDataKeys.Binding, out var binding);
        switch (binding)
        {
            case EvidenceDataKeys.BindingName:
                return named is not null && Matches(owner, evidence, [named]);
            case EvidenceDataKeys.BindingAll:
                var roots = index.GetTargetRoots(owner).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToList();
                return evidence.Kind == EvidenceKind.ValueReferencesInstallRoot && data.Count > 0
                    && data.All(p => index.GetOwners(p).Programs.All(x => x.Target == owner) && roots.Any(p.IsSameOrDescendantOf));
            default:
                return Matches(owner, evidence, data);
        }
    }

    /// <summary>FR-2: the default value of the same entry is read afresh and is still the own exe named like the subkey.</summary>
    private bool MainStillOwn(RemovalTarget owner, RegistryPath entry)
    {
        var bytes = registry.GetValueBytes(entry.Hive, RegistryView.Registry64, entry.PhysicalSubKey, string.Empty);
        if (bytes is null)
        {
            return false;
        }

        var paths = PathsOf(bytes);
        return paths is [var exe] && owner.Anchors.Executables.Contains(exe)
            && exe.Value.EndsWith(@"\" + entry.Name, StringComparison.OrdinalIgnoreCase)
            && index.GetOwners(exe).Programs.All(p => p.Target == owner);
    }

    /// <summary>FR-3: null when the counter may go. Every doubt keeps it: not exactly the number 1, a foreign registration (the
    /// other view, another spelling, a Windows Installer component), the file still at its path (also a pending move).</summary>
    internal Inspection? SharedDllRefusal(RegistryValueTarget value, RegistryValueBytes bytes)
    {
        if (RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()) is not RegistryDWordValue { Value: 1 }
            || SharedRegistryLocations.PathFromName(value.Key, value.ValueName, normalizer) is not { } path
            || files.GetQuarantineSource(path.Value) is not null)
        {
            return Skip("S-09");
        }

        var wow = value.Key.Segments.Count > 1 && value.Key.Segments[1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase);
        var other = wow ? RegistryView.Registry64 : RegistryView.Registry32;
        if (registry.GetValue(RegistryHive.LocalMachine, other, SharedFileData.SharedDllsKey, value.ValueName) is not null)
        {
            return Skip("S-09");
        }

        var shared = _context.GetSharedFileData(() => SharedFileData.Build(registry, normalizer, log));
        return shared.MsiAvailable && !shared.MsiClients.ContainsKey(path)
            && shared.SharedDlls.TryGetValue(path, out var entries) && entries.Count == 1
            ? null
            : Skip("S-09");
    }

    // The scan's High evidence can expire without a new installation appearing in the catalog.
    // Whole checks the very bytes that must match the verified export. ElementWise reads only the named evidence.
    private bool ReferencesStillValid(Finding finding, RegistryPath key, RegistrySnapshot? snapshot)
    {
        foreach (var evidence in finding.Evidence.Where(IsReference))
        {
            if (evidence.Program != finding.Owner.Program || !evidence.Data.TryGetValue(EvidenceDataKeys.ValueName, out var name))
            {
                return false;
            }

            var bytes = snapshot is null
                ? registry.GetValueBytes(key.Hive, RegistryView.Registry64, key.PhysicalSubKey, name)
                : snapshot.Keys[0].Values.FirstOrDefault(v => name.Equals(v.Name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (bytes is null || !Matches(finding.Owner, evidence, PathsOf(bytes)))
            {
                return false;
            }
        }

        return true;
    }

    private bool Matches(RemovalTarget owner, Evidence evidence, IReadOnlyList<NormalizedPath> references)
    {
        var exe = evidence.Kind == EvidenceKind.ValueReferencesProgramExe;
        if (!evidence.Data.TryGetValue(exe ? EvidenceDataKeys.Exe : EvidenceDataKeys.Root, out var expected))
        {
            return false;
        }

        foreach (var path in references)
        {
            if (index.GetOwners(path).Programs.Any(p => p.Target != owner))
            {
                continue;
            }

            if (exe ? path.Value.Equals(expected, StringComparison.OrdinalIgnoreCase) && owner.Anchors.Executables.Contains(path)
                : index.GetTargetRoots(owner).Any(r => r.Trust == RootTrust.Full
                    && r.Root.Path.Value.Equals(expected, StringComparison.OrdinalIgnoreCase) && path.IsSameOrDescendantOf(r.Root.Path)))
            {
                return true;
            }
        }

        return false;
    }

    private static Inspection RegistryError(RegistrySnapshotFailure failure) => failure switch
    {
        { Status: RegistryQuarantineStatus.SkippedRegistryLink } => Skip("S-04"),
        { Error: RegistryQuarantineError.NotFound } => Absent,
        { IoError: IoErrorKind.AccessDenied } => new(null, new(RemovalStatus.Failed, "AccessDenied")),
        _ => new(null, new(RemovalStatus.Failed, "BackupFailed")),
    };

    private bool Empty(FindingTarget target) => target switch
    {
        FileSystemTarget f => files.ListQuarantineSource(f.Path.Value).Count == 0,
        RegistryKeyTarget k => registry.GetSubKeyNames(k.Key.Hive, RegistryView.Registry64, k.Key.PhysicalSubKey).Count == 0
            && registry.GetValueNames(k.Key.Hive, RegistryView.Registry64, k.Key.PhysicalSubKey).Count == 0,
        _ => false,
    };

    private Inspection Whole(RemovalAction action)
    {
        var identities = new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase);
        void Capture(FindingTarget target)
        {
            if (target is FileSystemTarget f)
            {
                identities.Add(f.Path.Value, files.GetQuarantineSourceIdentity(f.Path.Value)
                    ?? throw new InvalidOperationException("Descendant vanished during inspection."));
            }
        }

        var input = new ConsolidationInput(guard, _context, index, _resolver, new HashSet<FindingTarget>(), 1, Capture);
        var results = new ConcurrentDictionary<Finding, Outcome>();
        var lookup = new FindingLookup([]);
        ContentWalker walker = action.Target is FileSystemTarget
            ? new FileContentWalker(files, normalizer, input, lookup, results, log)
            : new RegistryContentWalker(registry, normalizer, _paths, input, lookup, results, log);
        walker.Walk(action.Finding, Stop);
        Stop.ThrowIfCancellationRequested(); // BUG-049-01: a walk cut short gives no plan
        var result = results[action.Finding];
        if (result.Plan is not { Mode: ContentMode.Whole } plan)
        {
            return Skip(result.Plan?.Excluded.FirstOrDefault()?.RuleCode ?? "S-10");
        }

        if (action.Target is FileSystemTarget root)
        {
            action = action with
            {
                SizeBytes = result.Size ?? 0,
                ValidateTree = () => Unchanged(root, identities),
                ValidateMoved = slot => NothingNew(root, slot, identities),
            };
        }

        return new(action, null, plan.Included, identities);
    }

    /// <summary>
    /// BUG-049-02: every object now inside <paramref name="folder"/> passes the very check of an element removed on its own and is one
    /// of <paramref name="planned"/>, and all <paramref name="under"/> are there: then one move of the folder removes the same set.
    /// Anything else (new, vanished, refused, unreadable) keeps the folder from going whole. Read-only; "Stop" ends it.
    /// S-14 (P-108): with <paramref name="reuseListings"/> the guard reads each folder list once for all the elements; the folder
    /// itself and the comparison of the tree read afresh.
    /// </summary>
    public SubtreeInspection InspectSubtree(Finding finding, FileSystemTarget folder, IReadOnlySet<FindingTarget> planned,
        IReadOnlyList<FindingTarget> under,
        Func<string, FileObjectIdentity, bool> accepts, Action<int> inspected, bool reuseListings)
    {
        var (entries, refused) = ListSubtree(folder, planned, under);
        if (refused.Count > 0)
        {
            return new(null, refused); // something is new or gone: seen from the listings, before any element is judged
        }

        var identities = new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        var checkedCount = 0;
        var elements = reuseListings ? _context.ForSubtree() : _context; // a local: gone before anything moves
        foreach (var (child, target) in entries)
        {
            Stop.ThrowIfCancellationRequested();
            try
            {
                var inspection = Inspect(finding, target, child: true, subtree: child is { IsDirectory: true, IsReparsePoint: false },
                    context: elements);
                if (inspection is not { Refusal: null, Action.Identity: { } identity } || !accepts(child.Path, identity))
                {
                    refused.Add(target);
                    continue;
                }

                identities.Add(child.Path, identity);
                size += inspection.Action.SizeBytes;
                inspected(++checkedCount);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogInformation(e, "Removal: {Target} cannot be checked; its folder does not go whole.", target.Path);
                refused.Add(target);
            }
        }

        if (refused.Count > 0)
        {
            return new(null, refused);
        }

        // The folder itself last, right before its move, with the context of the run: every folder above it is read again.
        var own = Inspect(finding, folder, child: true, subtree: true);
        return own is { Refusal: null, Action: { Kind: QuarantineItemKind.Directory, Identity: { } id } action } && accepts(folder.Path.Value, id)
            ? new(action with
            {
                SizeBytes = size,
                ValidateTree = () => Unchanged(folder, identities),
                ValidateMoved = slot => NothingNew(folder, slot, identities),
            }, [])
            : new(null, [folder]);
    }

    /// <summary>The listings alone, no element is judged: what lies inside <paramref name="folder"/> now, and what of it is not
    /// planned or planned and gone. Every folder above a named one is then left out at once, not level by level.</summary>
    private (List<(FileSystemEntry Entry, FileSystemTarget Target)> Entries, List<FindingTarget> Refused) ListSubtree(
        FileSystemTarget folder, IReadOnlySet<FindingTarget> planned, IReadOnlyList<FindingTarget> under)
    {
        List<(FileSystemEntry, FileSystemTarget)> entries = [];
        List<FindingTarget> refused = [];
        var seen = new HashSet<FindingTarget>();
        var pending = new Stack<FileSystemTarget>();
        pending.Push(folder);
        while (pending.TryPop(out var current))
        {
            try
            {
                foreach (var child in files.ListQuarantineSource(current.Path.Value))
                {
                    Stop.ThrowIfCancellationRequested();
                    var path = normalizer.Normalize(child.Path, PathInputKind.Literal);
                    var target = path.IsSuccess ? new FileSystemTarget(path.Value, child.IsDirectory) : null;
                    if (target is null || !planned.Contains(target) || !seen.Add(target))
                    {
                        refused.Add(target ?? current);
                        continue;
                    }

                    entries.Add((child, target));
                    if (child is { IsDirectory: true, IsReparsePoint: false })
                    {
                        pending.Push(target);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogInformation(e, "Removal: the contents of {Folder} cannot be listed as a whole.", current.Path);
                refused.Add(current);
            }
        }

        if (seen.Count != under.Count)
        {
            var notListed = refused.ToHashSet();
            refused.AddRange(under.Where(t => !seen.Contains(t) && !InsideAny(t, notListed)));
        }

        return (entries, refused);
    }

    private bool Unchanged(FileSystemTarget root, Dictionary<string, FileObjectIdentity> identities)
    {
        var pending = new Stack<string>();
        pending.Push(root.Path.Value);
        var count = 0;
        while (pending.TryPop(out var folder))
        {
            foreach (var child in files.ListQuarantineSource(folder))
            {
                if (Stop.IsCancellationRequested)
                {
                    _validationStopped = true;
                    return false;
                }

                if (!identities.TryGetValue(child.Path, out var id) || id != files.GetQuarantineSourceIdentity(child.Path))
                {
                    return false;
                }

                // S-09: the checks of the elements took a while - a counter may have grown since.
                if (!child.IsDirectory && SharedNow(child.Path))
                {
                    return false;
                }

                count++;
                if (child.IsDirectory && !child.IsReparsePoint)
                {
                    pending.Push(child.Path);
                }
            }
        }

        return count == identities.Count;
    }

    private bool SharedNow(string path) =>
        normalizer.Normalize(path, PathInputKind.Literal) is not { IsSuccess: true } file || IsShared(file.Value);

    /// <summary>S-10: every object in the moved folder is one checked before the move, at the same place (identities survive a
    /// rename). Fewer is fine: what somebody deleted meanwhile is not ours to bring back. Not cut short by "Stop".</summary>
    private bool NothingNew(FileSystemTarget root, string slot, Dictionary<string, FileObjectIdentity> identities)
    {
        var pending = new Stack<string>();
        pending.Push(slot);
        while (pending.TryPop(out var folder))
        {
            foreach (var child in files.ListQuarantineSource(folder))
            {
                if (!identities.TryGetValue(root.Path.Value + child.Path[slot.Length..], out var id)
                    || id != files.GetQuarantineSourceIdentity(child.Path))
                {
                    return false;
                }

                if (child.IsDirectory && !child.IsReparsePoint)
                {
                    pending.Push(child.Path);
                }
            }
        }

        return true;
    }

    private static RegistryPath? KeyOf(FindingTarget target) => target switch
    {
        RegistryKeyTarget k => k.Key,
        RegistryValueTarget v => v.Key,
        _ => null,
    };

    private FileObjectIdentity? Identity(FileSystemTarget? file, out bool failed)
    {
        failed = false;
        try
        {
            return file is null ? null : files.GetQuarantineSourceIdentity(file.Path.Value);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Removal: the identity of {Target} cannot be read; it stays.", file);
            failed = true;
            return null;
        }
    }
}
