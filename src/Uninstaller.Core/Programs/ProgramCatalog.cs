using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Uninstaller.Core.Programs;

/// <summary>
/// F-017: sources → merge by explicit keys → enrichers (data patches) → classifiers (traits) → immutable <see cref="CatalogSnapshot"/>.
/// Every finished source and every finished enricher publishes a new snapshot at once (the fast registry source does not wait for
/// the slow ones). A failing source keeps its last good records. Nothing here knows a concrete source or classifier (FR-1).
/// </summary>
public sealed class ProgramCatalog
{
    private readonly IProgramSource[] _sources;
    private readonly IProgramEnricher[] _enrichers;
    private readonly IProgramClassifier[] _classifiers;
    private readonly InstallPathChecker _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<ProgramCatalog> _log;

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _sourceGate = new(1, 1);
    private readonly Lock _state = new();
    private readonly Dictionary<string, IReadOnlyList<ProgramRecord>> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceStatus> _statuses = new(StringComparer.Ordinal);
    // Patches per enricher id, by program id. "Fresh" = submitted by the run in progress; the others are from earlier runs and live
    // until replaced or until the run ends (ADR-011 p.2).
    private readonly Dictionary<string, Dictionary<string, ProgramPatch>> _patches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _fresh = new(StringComparer.Ordinal);
    private CatalogSnapshot _current = CatalogSnapshot.Empty;

    public ProgramCatalog(
        IEnumerable<IProgramSource> sources,
        IEnumerable<IProgramEnricher> enrichers,
        IEnumerable<IProgramClassifier> classifiers,
        InstallPathChecker paths,
        TimeProvider time,
        ILogger<ProgramCatalog> log)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(enrichers);
        ArgumentNullException.ThrowIfNull(classifiers);
        _sources = [.. sources];
        _enrichers = [.. enrichers];
        _classifiers = [.. classifiers];
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Raised on a pool thread, strictly in <see cref="CatalogSnapshot.Version"/> order. Handlers must not block (a UI marshals itself).</summary>
    public event EventHandler<CatalogChangedEventArgs>? Changed;

    public CatalogSnapshot Current => Volatile.Read(ref _current);

    /// <summary>The explicit refresh of the user (F5): what enrichers remember from earlier runs is measured again by the next one.</summary>
    public void ForgetMeasurements()
    {
        foreach (var enricher in _enrichers.OfType<IResettableEnricher>())
        {
            enricher.Reset();
        }
    }

    public Task LoadAsync(CancellationToken ct) => RefreshAsync(null, ct);

    /// <summary>Re-reads the given sources (null = all) and re-runs the enrichers. Completes when sources and enrichers are done.</summary>
    /// <exception cref="OperationCanceledException">Cancelled; the snapshots published so far stay valid.</exception>
    /// <param name="sourcesRead">Called once the sources are read, before the enrichers start (ADR-013: after it a newer request may cancel this run).</param>
    public Task RefreshAsync(IReadOnlySet<string>? sourceIds, CancellationToken ct, Action? sourcesRead = null) =>
        Task.Run(() => RefreshCoreAsync(sourceIds, ct, sourcesRead), ct);

    private async Task RefreshCoreAsync(IReadOnlySet<string>? sourceIds, CancellationToken ct, Action? sourcesRead)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = _paths.CreateSession();
            if (!_sources.Any(s => sourceIds is null || sourceIds.Contains(s.Id)))
            {
                return;
            }

            var snapshot = await ReadSourcesAsync(sourceIds, session, ct, sourcesRead).ConfigureAwait(false);
            var scope = Scope(snapshot, sourceIds);
            foreach (var enricher in _enrichers.Where(e => !e.AffectsOwnership))
            {
                await RunEnricherAsync(enricher, session, scope, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    // Workflow checks serialize with source reads, but never queue behind background folder sizing.
    internal Task<CatalogSnapshot> RefreshOwnersAsync(CancellationToken ct) =>
        Task.Run(() => ReadSourcesAsync(null, _paths.CreateSession(), ct, ownersOnly: true), ct);

    private static IReadOnlySet<string>? Scope(CatalogSnapshot snapshot, IReadOnlySet<string>? sourceIds) =>
        sourceIds is null ? null : snapshot.Programs.Where(p => sourceIds.Contains(p.SourceId))
            .Select(p => p.Id.Value).ToHashSet(StringComparer.Ordinal);

    private async Task<CatalogSnapshot> ReadSourcesAsync(IReadOnlySet<string>? sourceIds, InstallPathSession session, CancellationToken ct,
        Action? sourcesRead = null, bool ownersOnly = false)
    {
        await _sourceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var selected = _sources.Where(s => sourceIds is null || sourceIds.Contains(s.Id)).ToList();
            if (selected.Count == 0)
            {
                return Current;
            }

            Dictionary<string, SourceStatus?> previous;
            lock (_state)
            {
                previous = selected.ToDictionary(s => s.Id, s => _statuses.GetValueOrDefault(s.Id), StringComparer.Ordinal);
                foreach (var source in selected)
                {
                    _statuses[source.Id] = new SourceStatus(SourceState.Loading, null);
                }
            }

            try
            {
                await Task.WhenAll(selected.Select(s => RunSourceAsync(s, session, ct))).ConfigureAwait(false);
                NotifySourcesRead(sourcesRead);
                var scope = Scope(Current, sourceIds);
                foreach (var enricher in _enrichers.Where(e => e.AffectsOwnership))
                {
                    await RunEnricherAsync(enricher, session, scope, ct, required: ownersOnly).ConfigureAwait(false);
                }

                return Current;
            }
            catch (OperationCanceledException)
            {
                RestoreUnfinished(previous);
                throw;
            }
        }
        finally
        {
            _sourceGate.Release();
        }
    }

    /// <summary>Cancelled refresh: sources that never finished must not stay "Loading" for ever (R1-3). Not published; the next snapshot shows it.</summary>
    private void RestoreUnfinished(Dictionary<string, SourceStatus?> previous)
    {
        lock (_state)
        {
            foreach (var (id, old) in previous)
            {
                if (_statuses.TryGetValue(id, out var now) && now.State == SourceState.Loading)
                {
                    if (old is { } value)
                    {
                        _statuses[id] = value;
                    }
                    else
                    {
                        _statuses.Remove(id);
                    }
                }
            }
        }
    }

    private async Task RunSourceAsync(IProgramSource source, InstallPathSession session, CancellationToken ct)
    {
        IReadOnlyList<ProgramRecord>? records = null;
        SourceStatus status;
        try
        {
            var result = await source.ReadAsync(ct).ConfigureAwait(false);
            records = result.Records;
            status = result.Status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Program source {Source} failed; its last good records are kept.", source.Id);
            status = new SourceStatus(SourceState.Failed, e.Message);
        }

        lock (_state)
        {
            if (records is not null)
            {
                _records[source.Id] = records;
            }

            _statuses[source.Id] = status;
            Publish(session);
        }
    }

    private void NotifySourcesRead(Action? sourcesRead)
    {
        try
        {
            sourcesRead?.Invoke();
        }
        catch (Exception e)
        {
            _log.LogError(e, "The sourcesRead callback threw; the refresh continues.");
        }
    }

    private async Task RunEnricherAsync(IProgramEnricher enricher, InstallPathSession session, IReadOnlySet<string>? scope, CancellationToken ct,
        bool required = false)
    {
        lock (_state)
        {
            // Patches of programs outside a partial run's scope are not renewed by it: they count as fresh so the run's end keeps them.
            _fresh[enricher.Id] = scope is null || !_patches.TryGetValue(enricher.Id, out var old)
                ? new HashSet<string>(StringComparer.Ordinal)
                : old.Keys.Where(k => !scope.Contains(k)).ToHashSet(StringComparer.Ordinal);
        }

        try
        {
            await enricher.EnrichAsync(Current, new PatchSink(this, enricher.Id, session, scope), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // patches of both sets stay (ADR-011 p.2)
        }
        catch (Exception e) when (!required)
        {
            _log.LogError(e, "Program enricher {Enricher} failed; the others continue.", enricher.Id);
            return;
        }

        lock (_state)
        {
            // The run is over: patches of earlier runs that this run did not renew are dropped.
            if (_patches.TryGetValue(enricher.Id, out var patches) && _fresh.TryGetValue(enricher.Id, out var fresh))
            {
                var dropped = patches.Keys.Where(k => !fresh.Contains(k)).ToList();
                foreach (var key in dropped)
                {
                    patches.Remove(key);
                }

                if (dropped.Count > 0)
                {
                    Publish(session);
                }
            }
        }
    }

    private void SubmitPatches(string enricherId, IReadOnlyCollection<ProgramPatch> submitted, InstallPathSession session)
    {
        ArgumentNullException.ThrowIfNull(submitted);
        lock (_state)
        {
            if (!_patches.TryGetValue(enricherId, out var patches))
            {
                _patches[enricherId] = patches = new Dictionary<string, ProgramPatch>(StringComparer.Ordinal);
            }

            var fresh = _fresh[enricherId];
            foreach (var patch in submitted)
            {
                patches[patch.Id.Value] = patch;
                fresh.Add(patch.Id.Value);
            }

            Publish(session);
        }
    }

    private sealed class PatchSink(ProgramCatalog catalog, string enricherId, InstallPathSession session, IReadOnlySet<string>? scope) : IPatchSink
    {
        public IReadOnlySet<string>? Scope { get; } = scope;

        public void Submit(IReadOnlyCollection<ProgramPatch> patches) => catalog.SubmitPatches(enricherId, patches, session);
    }

    /// <summary>Builds the next snapshot, stores it and raises <see cref="Changed"/>. The caller holds <see cref="_state"/>.</summary>
    private void Publish(InstallPathSession session)
    {
        var previous = _current;
        var programs = Build(session);
        var next = new CatalogSnapshot(previous.Version + 1, programs, _statuses.ToImmutableDictionary(StringComparer.Ordinal));
        var diff = CatalogDiff.Between(previous, next);
        if (diff.IsEmpty && SameStatuses(previous.Sources, next.Sources))
        {
            return; // F-026 FR-5: nothing changed, no snapshot and no event
        }

        Volatile.Write(ref _current, next);
        try
        {
            Changed?.Invoke(this, new CatalogChangedEventArgs(next, diff));
        }
        catch (Exception e)
        {
            _log.LogError(e, "A catalog change handler threw; the catalog is not affected.");
        }
    }

    private static bool SameStatuses(ImmutableDictionary<string, SourceStatus> a, ImmutableDictionary<string, SourceStatus> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || other != value)
            {
                return false;
            }
        }

        return true;
    }

    private ImmutableArray<InstalledProgram> Build(InstallPathSession session)
    {
        var records = _sources.SelectMany(s => _records.TryGetValue(s.Id, out var r) ? r : []);
        var merged = ProgramMerger.Merge(records);
        var programs = merged.ToArray();
        var originals = ApplyPatches(programs);

        var context = new ClassificationContext(DateOnly.FromDateTime(_time.GetLocalNow().DateTime), session);
        Parallel.For(0, programs.Length, i =>
        {
            var program = programs[i];
            var traits = ProgramTraits.None;
            var pathState = InstallPathState.NoPaths;
            foreach (var classifier in _classifiers)
            {
                var result = classifier.Classify(program, context);
                traits |= result.Traits;
                pathState = (InstallPathState)Math.Max((int)pathState, (int)result.PathState);
            }

            if (originals?[i] is { } original)
            {
                // A patch must not weaken S-15: protection earned by the data BEFORE the patch (e.g. a system name) stays (ADR-011 p.4, BUG-M2-01).
                foreach (var classifier in _classifiers)
                {
                    traits |= classifier.Classify(original, context).Traits & ProtectiveTraits;
                }
            }

            programs[i] = program with { Traits = traits, PathState = pathState };
        });

        return ImmutableCollectionsMarshal.AsImmutableArray(programs);
    }

    private const ProgramTraits ProtectiveTraits = ProgramTraits.System | ProgramTraits.NoLeftoverSearch;

    /// <summary>Applies the stored patches in place; returns the pre-patch program for every program a patch changed (null when no patches).</summary>
    private InstalledProgram?[]? ApplyPatches(InstalledProgram[] programs)
    {
        if (_patches.Count == 0)
        {
            return null;
        }

        var originals = new InstalledProgram?[programs.Length];
        var index = new Dictionary<string, int>(programs.Length, StringComparer.Ordinal);
        for (var i = 0; i < programs.Length; i++)
        {
            index[programs[i].Id.Value] = i;
        }

        foreach (var enricher in _enrichers)
        {
            if (!_patches.TryGetValue(enricher.Id, out var patches))
            {
                continue;
            }

            foreach (var patch in patches.Values)
            {
                if (!index.TryGetValue(patch.Id.Value, out var i))
                {
                    continue; // the program is gone since the patch was made
                }

                try
                {
                    var before = programs[i];
                    var data = PatchConstraints.Enforce(programs[i].Data, patch.Apply(programs[i].Data));
                    programs[i] = programs[i] with { Data = data, DisplayName = data.DisplayName ?? data.KeyName ?? programs[i].Id.Value };
                    originals[i] ??= before;
                }
                catch (Exception e)
                {
                    _log.LogError(e, "A patch of enricher {Enricher} for {Program} threw and was skipped.", enricher.Id, patch.Id);
                }
            }
        }

        return originals;
    }
}
