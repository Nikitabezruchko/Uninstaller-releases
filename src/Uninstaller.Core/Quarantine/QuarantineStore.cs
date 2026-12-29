using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-038 (ADR-004): the quarantine of every supported volume. Singleton; thread-safe. The constructor does no I/O. Moving items
/// is F-083, registry export and deletion F-039 (<see cref="RegistryQuarantine"/> only), purging F-041–F-043. All logic goes through IFileSystem/ISystemEnvironment/TimeProvider.
/// </summary>
public sealed class QuarantineStore : IQuarantineStore
{
    private readonly ISystemEnvironment _environment;
    private readonly IJournal _journal;
    private readonly IQuarantineReconcileRule[] _rules;
    private readonly OperationIdGenerator _ids;
    private readonly Lazy<Task<QuarantineReconcileReport>> _reconcile;

    /// <summary>Operations opened by this instance (this run): never reconciled (P-13 review R1-1 / S1-1) and never purged by the age
    /// (F-041 FR-3). The user may purge one once its removal has finished.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _ownOperations = new();
    private readonly ConcurrentDictionary<Guid, byte> _liveSessions = new(); // the removal has not finished yet: nothing purges such a record

    /// <summary>Appends to existing manifests (reconciliation, AppendAsync) one at a time.</summary>
    private readonly Lock _appendGate = new();

    public QuarantineStore(
        IFileSystem files,
        IRegistry registry,
        ISystemEnvironment environment,
        ISettingsStore settings,
        ISafetyGuard guard,
        IJournal journal,
        TimeProvider time,
        IEnumerable<IQuarantineReconcileRule> rules,
        ILogger<QuarantineStore> logger)
        : this(files, registry, environment, settings, guard, journal, time, rules, logger, rootOverride: null)
    {
    }

    /// <param name="rootOverride">Integration tests only (S-17): the quarantine root of a volume inside the test folder.</param>
    internal QuarantineStore(
        IFileSystem files,
        IRegistry registry,
        ISystemEnvironment environment,
        ISettingsStore settings,
        ISafetyGuard guard,
        IJournal journal,
        TimeProvider time,
        IEnumerable<IQuarantineReconcileRule> rules,
        ILogger<QuarantineStore> logger,
        Func<VolumeInfo, string>? rootOverride)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(logger);
        Guard = guard;
        Files = files;
        Registry = registry;
        _environment = environment;
        _journal = journal;
        Settings = settings;
        _purger = new QuarantinePurger(this);
        Time = time;
        Logger = logger;

        // The file-system rule is built in; features add theirs (FR-18). The first rule that applies wins.
        _rules = [new FileSystemReconcileRule(environment), .. rules];
        _ids = new OperationIdGenerator(time);
        Roots = new QuarantineRoots(files, environment, settings, guard, journal, time, logger, rootOverride);
        _reconcile = new Lazy<Task<QuarantineReconcileReport>>(() => Task.Run(ReconcileCoreAsync));
    }

    /// <summary>F-041 FR-3: records being restored (F-040) are not purged meanwhile; a counter per operation.</summary>
    private readonly Dictionary<Guid, int> _restoring = [];
    private readonly HashSet<Guid> _purging = [];
    private readonly Dictionary<Guid, int> _restoreWaiting = [];
    private readonly Lock _restoringGate = new();
    private readonly QuarantinePurger _purger;

    internal ISafetyGuard Guard { get; }

    internal ISettingsStore Settings { get; }

    internal IJournal Journal => _journal;

    /// <summary>F-041 FR-3: the operation is live in this run (its executor works on it) or a restore of it is in progress.</summary>
    internal bool IsOperationBusy(Guid operationId)
    {
        if (_ownOperations.ContainsKey(operationId))
        {
            return true;
        }

        lock (_restoringGate)
        {
            return _restoring.ContainsKey(operationId);
        }
    }

    /// <summary>F-041 FR-3 / S1-1: marks the operation as being restored until the returned scope is disposed. Mutually exclusive
    /// with a purge of the same operation: if one is running, waits until it ends (a purge of one item is short).</summary>
    internal async Task<IDisposable> BeginRestoreAsync(Guid operationId, CancellationToken cancellationToken)
    {
        // P-44 R2-1: while this restore waits, no NEW purge of the operation may start (TryBeginPurge refuses), so the restore
        // waits for the one item being purged, not for the whole record. Only makes a purge refuse more often (safe direction).
        lock (_restoringGate)
        {
            _restoreWaiting[operationId] = _restoreWaiting.GetValueOrDefault(operationId) + 1;
        }

        try
        {
            while (true)
            {
                lock (_restoringGate)
                {
                    if (!_purging.Contains(operationId))
                    {
                        _restoring[operationId] = _restoring.GetValueOrDefault(operationId) + 1;
                        return new RestoreScope(this, operationId);
                    }
                }

                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_restoringGate)
            {
                var left = _restoreWaiting.GetValueOrDefault(operationId) - 1;
                if (left <= 0)
                {
                    _restoreWaiting.Remove(operationId);
                }
                else
                {
                    _restoreWaiting[operationId] = left;
                }
            }
        }
    }

    /// <summary>P-44 R2-1: a restore of the operation is waiting for the running purge to let go.</summary>
    internal bool IsRestoreWaiting(Guid operationId)
    {
        lock (_restoringGate)
        {
            return _restoreWaiting.ContainsKey(operationId);
        }
    }

    /// <summary>S1-1: atomically reserves the operation for a purge, or null if its removal is still running, it is being restored or
    /// purged, or — unless the user asked for this purge — it belongs to this run (F-041 FR-3). The reservation is held from the checks
    /// to the journal entry. A finished operation never becomes live again.</summary>
    internal IDisposable? TryBeginPurge(Guid operationId, bool byUser = false)
    {
        if (_liveSessions.ContainsKey(operationId) || (!byUser && _ownOperations.ContainsKey(operationId)))
        {
            return null;
        }

        lock (_restoringGate)
        {
            return _restoring.ContainsKey(operationId) || _restoreWaiting.ContainsKey(operationId) || !_purging.Add(operationId)
                ? null : new PurgeScope(this, operationId);
        }
    }

    private sealed class PurgeScope(QuarantineStore store, Guid operationId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (store._restoringGate)
            {
                store._purging.Remove(operationId);
            }
        }
    }

    private sealed class RestoreScope(QuarantineStore store, Guid operationId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (store._restoringGate)
            {
                var left = store._restoring.GetValueOrDefault(operationId) - 1;
                if (left <= 0)
                {
                    store._restoring.Remove(operationId);
                }
                else
                {
                    store._restoring[operationId] = left;
                }
            }
        }
    }

    internal IFileSystem Files { get; }

    /// <summary>F-039: the registry items of a session are read, exported and deleted through it.</summary>
    internal IRegistry Registry { get; }

    internal ISystemEnvironment Environment => _environment;

    internal TimeProvider Time { get; }

    internal ILogger Logger { get; }

    internal QuarantineRoots Roots { get; }

    public QuarantineSession OpenSession(QuarantineSessionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(info.Program);
        ArgumentNullException.ThrowIfNull(info.Program.Name);
        ArgumentNullException.ThrowIfNull(info.Program.ProgramId);
        if (!Enum.IsDefined(info.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(info), info.Mode, "Undefined mode.");
        }

        var operationId = _ids.Next();
        _ownOperations.TryAdd(operationId, 0);
        _liveSessions.TryAdd(operationId, 0);
        return new QuarantineSession(this, operationId, info, Time.GetUtcNow());
    }

    public Task<IReadOnlyList<QuarantineRecord>> EnumerateAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Enumerate(cancellationToken), cancellationToken);

    public Task<QuarantineReconcileReport> ReconcileAsync() => _reconcile.Value;

    /// <summary>Restored/Purged (F-040–F-043) for an item from EnumerateAsync; IncompatibleVersion → NotAppendable. Null = written.</summary>
    public Task<QuarantineFailure?> AppendAsync(
        QuarantineItem item, QuarantineOutcome outcome, string? reasonCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (outcome is not (QuarantineOutcome.Restored or QuarantineOutcome.Purged or QuarantineOutcome.Dismissed))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Only Restored, Purged and Dismissed are appended to an existing record.");
        }

        return Task.Run(() => Append(item, outcome, reasonCode), cancellationToken);
    }

    public Task<QuarantinePurgeItemResult> PurgeItemAsync(QuarantineItem item, string reasonCode, CancellationToken cancellationToken = default) =>
        _purger.PurgeItemAsync(item, reasonCode, cancellationToken);

    public bool IsOperationLive(Guid operationId)
    {
        if (_liveSessions.ContainsKey(operationId))
        {
            return true;
        }

        lock (_restoringGate)
        {
            return _restoring.ContainsKey(operationId);
        }
    }

    /// <summary>F-062 FR-8: some operation of this run may still use the quarantine folder it already chose: a removal whose session is
    /// live, a restore, or an age/limit/manual purge in progress. Cheap, in memory. Not part of <see cref="IQuarantineStore"/>.</summary>
    public bool IsQuarantineInUse
    {
        get
        {
            if (!_liveSessions.IsEmpty || _purger.IsRunning)
            {
                return true;
            }

            lock (_restoringGate)
            {
                return _restoring.Count > 0;
            }
        }
    }

    /// <summary>The removal that opened the session has finished (RemovalFinished is written): the record is no longer "running" and the
    /// user may purge it. Age purges still skip it until the app restarts (F-041 FR-3).</summary>
    internal void EndSession(Guid operationId) => _liveSessions.TryRemove(operationId, out _);

    public Task<bool> RemoveFinishedRecordAsync(Guid operationId, CancellationToken cancellationToken = default) =>
        _purger.RemoveFinishedRecordAsync(operationId, cancellationToken);

    public Task<bool> DismissRestoredAsync(Guid operationId, CancellationToken cancellationToken = default) =>
        _purger.DismissRestoredAsync(operationId, cancellationToken);

    public Task<QuarantinePurgeReport> PurgeAfterRebootAsync(CancellationToken cancellationToken = default) =>
        _purger.RunAfterRebootAsync(cancellationToken);

    public Task PurgeItemsAsync(IReadOnlyList<QuarantineItem> items, string reasonCode, Func<QuarantineItem, bool> allow,
        Action<QuarantineItem, QuarantinePurgeItemResult> report, CancellationToken cancellationToken = default) =>
        _purger.PurgeItemsAsync(items, reasonCode, allow, report, cancellationToken);

    public Task<QuarantinePurgeReport> PurgeExpiredAsync(CancellationToken cancellationToken = default) =>
        _purger.RunExpiredAsync(cancellationToken);

    public Task<bool> IsSlotAbsentAsync(QuarantineItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Task.Run(
            () =>
            {
                if (item.Slot is null)
                {
                    return true;
                }

                try
                {
                    var folder = item.ManifestPath[..item.ManifestPath.LastIndexOf('\\')];
                    return Files.GetEntry(QuarantineLayout.Join(folder, item.Slot)) is null;
                }
                catch (Exception e) when (e is SystemIoException or ArgumentException)
                {
                    Logger.LogWarning(e, "Quarantine: the slot of item {Item} of {Manifest} cannot be checked.", item.Number, item.ManifestPath);
                    return false; // not known: the slot counts as taken
                }
            },
            cancellationToken);
    }

    // ---- enumeration (FR-13 – FR-15) ----

    private IReadOnlyList<QuarantineRecord> Enumerate(CancellationToken cancellationToken)
    {
        var parts = new List<(Guid OperationId, ManifestReadResult Read)>();
        var roots = Roots.EnumerationRoots(out var incomplete);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            incomplete |= !ReadRoot(root, parts, cancellationToken);
        }

        var systemRoot = SystemDriveRoot();
        return new QuarantineListing([.. parts
            .GroupBy(p => p.OperationId)
            .OrderBy(g => g.Key.ToString("D"), StringComparer.Ordinal)
            .Select(g =>
            {
                var reads = g.Select(p => p.Read).ToList();
                var header = reads.Where(r => r.Header is not null)
                    .OrderBy(r => systemRoot is not null && QuarantineLayout.VolumeRootOf(r.Part.RootPath).Equals(systemRoot, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .Select(r => r.Header)
                    .FirstOrDefault();
                return new QuarantineRecord(g.Key, header, [.. reads.Select(r => r.Part)]);
            })], incomplete);
    }

    /// <summary>One root: its record folders with a manifest (FR-14). Links are never read; errors of one root do not stop others.
    /// False — something in the root could not be read (an absent root or manifest is not an error).</summary>
    private bool ReadRoot(string root, List<(Guid, ManifestReadResult)> parts, CancellationToken cancellationToken)
    {
        IReadOnlyList<FileSystemEntry> children;
        try
        {
            var entry = Files.GetEntry(root);
            if (entry is null)
            {
                return true;
            }

            if (entry.IsReparsePoint || !entry.IsDirectory)
            {
                Logger.LogWarning("Quarantine: the root {Root} is a link or not a folder; it is not read.", root);
                return false;
            }

            children = Files.EnumerateDirectory(root);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            Logger.LogWarning(e, "Quarantine: the root {Root} cannot be read: {Reason}", root, e.Message);
            return e is SystemIoException { Kind: IoErrorKind.NotFound };
        }

        var complete = true;
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QuarantineLayout.IsRecordFolder(child, out var operationId))
            {
                continue;
            }

            var manifest = QuarantineLayout.Join(child.Path, QuarantineLayout.ManifestFileName);
            byte[] content;
            try
            {
                // A link or a folder in place of the manifest is WrongEntryType: never read through (S-13).
                content = Files.ReadAllBytes(manifest);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                continue;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                Logger.LogWarning(e, "Quarantine: the manifest {Manifest} cannot be read: {Reason}", manifest, e.Message);
                complete = false;
                continue;
            }

            var read = ManifestReader.Read(content, operationId, root, manifest);
            if (read.DamagedLines.Count > 0)
            {
                Logger.LogWarning(
                    "Quarantine: the manifest {Manifest} has unreadable line(s) {Lines}; they are skipped.", manifest, string.Join(", ", read.DamagedLines));
            }

            if (read.IgnoredLines.Count > 0)
            {
                Logger.LogWarning(
                    "Quarantine: the manifest {Manifest} has line(s) {Lines} of an unknown kind or item; they are ignored.", manifest, string.Join(", ", read.IgnoredLines));
            }

            if (read.RejectedSlotLines.Count > 0)
            {
                Logger.LogWarning(
                    "Quarantine: the manifest {Manifest} has line(s) {Lines} with a slot outside the record layout; those items have no slot.",
                    manifest, string.Join(", ", read.RejectedSlotLines));
            }

            parts.Add((operationId, read));
        }

        return complete;
    }

    private string? SystemDriveRoot()
    {
        var drive = _environment.GetKnownFolder(KnownFolder.SystemDrive);
        return drive is null ? null : QuarantineLayout.VolumeRootOf(drive.Length == 2 ? drive + "\\" : drive);
    }

    // ---- reconciliation (FR-16 – FR-19) ----

    private async Task<QuarantineReconcileReport> ReconcileCoreAsync()
    {
        int checkedItems = 0, moved = 0, notMoved = 0, notFound = 0, noRule = 0, skipped = 0;
        try
        {
            var trusted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in Enumerate(CancellationToken.None))
            {
                // FR-17: only interrupted items. An operation of this run is live — its executor writes the outcomes.
                if (_ownOperations.ContainsKey(record.OperationId))
                {
                    Logger.LogInformation("Quarantine: operation {Operation} is of this run; it is not reconciled.", record.OperationId);
                    continue;
                }

                foreach (var part in record.Parts)
                {
                    var incomplete = part.Items.Where(i => i.State == QuarantineItemState.Incomplete ||
                        (i.State is QuarantineItemState.InQuarantine or QuarantineItemState.PendingReboot && QuarantineLayout.IsFileSystemKind(i.Kind)
                        && record.Header is not null && record.Parts.All(p => p.Header == record.Header)
                        && (record.Flags & ~QuarantineRecordFlags.Damaged) == 0)).ToList();
                    if (incomplete.Count == 0)
                    {
                        continue;
                    }

                    if (part.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
                    {
                        Logger.LogInformation("Quarantine: {Manifest} has a newer schema; it is not reconciled.", part.ManifestPath);
                        skipped++;
                        continue;
                    }

                    if (!trusted.TryGetValue(part.RootPath, out var isTrusted))
                    {
                        isTrusted = Roots.IsTrustedAsIs(part.RootPath);
                        trusted[part.RootPath] = isTrusted;
                    }

                    if (!isTrusted)
                    {
                        // Reconciliation never secures a root or creates a marker: such a part waits for an open by an operation.
                        Logger.LogWarning("Quarantine: the root {Root} is not protected as expected; {Manifest} is not reconciled.", part.RootPath, part.ManifestPath);
                        skipped++;
                        continue;
                    }

                    var terminated = false;
                    foreach (var item in incomplete)
                    {
                        checkedItems++;
                        var rule = _rules.FirstOrDefault(r => r.AppliesTo(item));
                        if (rule is null)
                        {
                            noRule++;
                            Logger.LogWarning(
                                "Quarantine: no reconciliation rule for {Kind} item {Number} of {Manifest}; it stays incomplete.", item.KindCode, item.Number, part.ManifestPath);
                            continue;
                        }

                        // A restore found by reconciliation records no actual path: after "keep both" the object at the
                        // source may be another one (review P-18 R1-4).
                        var result = TryReconcile(rule, item);
                        if (result is not { } found || !TryAppendOutcome(part.ManifestPath, item.Number, found.Outcome, found.ReasonCode, ref terminated))
                        {
                            continue;
                        }

                        switch (found.ReasonCode)
                        {
                            case null when found.Outcome == QuarantineOutcome.Moved:
                                moved++;
                                break;
                            case QuarantineReasons.InterruptedNotMoved:
                                notMoved++;
                                break;
                            case QuarantineReasons.InterruptedNotFound:
                                notFound++;
                                break;
                            default:
                                break;
                        }

                        Logger.LogInformation(
                            "Quarantine: reconciled {Source} of operation {Operation}: {Outcome} {Reason}.", item.Source, item.OperationId, found.Outcome, found.ReasonCode);
                        await JournalReconciledAsync(record, item, found.Outcome, found.ReasonCode).ConfigureAwait(false);
                    }
                }
            }
        }
#pragma warning disable CA1031 // The reconciliation never faults (IQuarantineStore contract): any failure is logged and it ends.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Logger.LogError(e, "Quarantine: the reconciliation stopped: {Reason}", e.Message);
        }

        var report = new QuarantineReconcileReport(checkedItems, moved, notMoved, notFound, noRule, skipped);
        Logger.LogInformation("Quarantine: reconciliation done: {Report}.", report);
        return report;
    }

    private (QuarantineOutcome Outcome, string? ReasonCode)? TryReconcile(IQuarantineReconcileRule rule, QuarantineItem item)
    {
        try
        {
            return rule.Reconcile(item, Files);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            Logger.LogWarning(e, "Quarantine: item {Number} of {Manifest} cannot be checked: {Reason}", item.Number, item.ManifestPath, e.Message);
            return null;
        }
    }

    internal bool TryAppendOutcome(string manifest, int number, QuarantineOutcome outcome, string? reason, ref bool terminated, string? actualPath = null, string? proof = null)
    {
        lock (_appendGate)
        {
            try
            {
                if (!terminated)
                {
                    JsonLines.TerminateLastLine(Files, manifest);
                    terminated = true;
                }

                Files.AppendLine(manifest, ManifestCodec.EncodeOutcome(Time.GetUtcNow(), number, outcome, reason, actualPath: actualPath, proof: proof));
                return true;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                terminated = false;
                Logger.LogError(e, "Quarantine: cannot write the outcome of item {Number} to {Manifest}: {Reason}", number, manifest, e.Message);
                return false;
            }
        }
    }

    private async Task JournalReconciledAsync(QuarantineRecord record, QuarantineItem item, QuarantineOutcome outcome, string? reason)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal) { ["outcome"] = outcome.ToString() };
        if (reason is not null)
        {
            data["reason"] = reason;
        }

        var program = record.Header?.Info.Program;
        var entry = new JournalEntry(JournalActionKind.QuarantineReconciled, JournalResult.Ok)
        {
            OperationId = item.OperationId,
            Program = program is null ? null : new JournalProgram(program.Name, program.Version, program.Publisher),
            Target = new JournalTarget(TargetType(item.Kind), item.Source, item.ValueName),
            Data = data,
        };

        // The journal failing changes nothing on disk: only the diagnostic log (design §4.6).
        var written = await _journal.WriteAsync(entry).ConfigureAwait(false);
        if (!written.Succeeded)
        {
            Logger.LogError("Quarantine: the journal cannot record the reconciliation of {Source} ({Error}).", item.Source, written.Error);
        }
    }

    internal static JournalTargetType TargetType(QuarantineItemKind kind) => kind switch
    {
        QuarantineItemKind.File or QuarantineItemKind.Directory or QuarantineItemKind.Link => JournalTargetType.FileSystem,
        QuarantineItemKind.RegistryKey => JournalTargetType.RegistryKey,
        QuarantineItemKind.RegistryValue => JournalTargetType.RegistryValue,
        QuarantineItemKind.Service => JournalTargetType.Service,
        QuarantineItemKind.ScheduledTask => JournalTargetType.ScheduledTask,
        QuarantineItemKind.FirewallRule => JournalTargetType.FirewallRule,
        _ => JournalTargetType.Unknown,
    };

    // ---- Restored / Purged ----

    /// <summary>P-77: Purged for a batch of <see cref="QuarantinePurger"/>, which holds the reservation of the operation and has just
    /// verified the item in its own read of the manifest: nothing is re-read. The last line is terminated once per batch.</summary>
    internal QuarantineFailure? AppendPurgedInBatch(QuarantineItem item, string reason, ref bool terminated)
    {
        lock (_appendGate)
        {
            try
            {
                // A vanished manifest must not be started anew by the append.
                if (Files.GetEntry(item.ManifestPath) is not { IsDirectory: false, IsReparsePoint: false })
                {
                    return new QuarantineFailure(QuarantineFailureKind.ManifestWriteFailed, item.ManifestPath, IoErrorKind.NotFound);
                }

                if (!terminated)
                {
                    JsonLines.TerminateLastLine(Files, item.ManifestPath);
                    terminated = true;
                }

                Files.AppendLine(item.ManifestPath, ManifestCodec.EncodeOutcome(Time.GetUtcNow(), item.Number, QuarantineOutcome.Purged, reason));
                return null;
            }
            catch (SystemIoException e)
            {
                Logger.LogError(e, "Quarantine: cannot write Purged of item {Number} to {Manifest}: {Reason}", item.Number, item.ManifestPath, e.Message);
                return new QuarantineFailure(QuarantineFailureKind.ManifestWriteFailed, item.ManifestPath, e.Kind);
            }
        }
    }

    private QuarantineFailure? Append(QuarantineItem item, QuarantineOutcome outcome, string? reason)
    {
        lock (_appendGate)
        {
            try
            {
                var read = ManifestReader.Read(Files.ReadAllBytes(item.ManifestPath), item.OperationId, item.RootPath, item.ManifestPath);
                if (read.Part.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
                {
                    return new QuarantineFailure(QuarantineFailureKind.NotAppendable, item.ManifestPath);
                }

                if (!read.Part.Items.Any(i => i.Number == item.Number))
                {
                    throw new ArgumentException(
                        string.Create(CultureInfo.InvariantCulture, $"Item {item.Number} is not in {item.ManifestPath}."), nameof(item));
                }

                // S1-1: Purged ends the life of an item that is still "in quarantine" at this very moment, never of a restored one.
                if (outcome == QuarantineOutcome.Purged
                    && read.Part.Items.First(i => i.Number == item.Number).State != QuarantineItemState.InQuarantine)
                {
                    return new QuarantineFailure(QuarantineFailureKind.NotAppendable, item.ManifestPath);
                }

                // P-94: Dismissed only ever takes a restored item out of the list.
                if (outcome == QuarantineOutcome.Dismissed
                    && read.Part.Items.First(i => i.Number == item.Number).State != QuarantineItemState.Restored)
                {
                    return new QuarantineFailure(QuarantineFailureKind.NotAppendable, item.ManifestPath);
                }

                JsonLines.TerminateLastLine(Files, item.ManifestPath);
                Files.AppendLine(item.ManifestPath, ManifestCodec.EncodeOutcome(Time.GetUtcNow(), item.Number, outcome, reason));
                return null;
            }
            catch (SystemIoException e)
            {
                Logger.LogError(e, "Quarantine: cannot write {Outcome} of item {Number} to {Manifest}: {Reason}", outcome, item.Number, item.ManifestPath, e.Message);
                return new QuarantineFailure(QuarantineFailureKind.ManifestWriteFailed, item.ManifestPath, e.Kind);
            }
        }
    }
}
