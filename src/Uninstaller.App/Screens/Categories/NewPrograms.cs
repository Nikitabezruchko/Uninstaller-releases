using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Screens.Categories;

/// <summary>
/// "Since the last start": the list of the previous run is read once and stays the reference until the application closes. A program
/// that was removed and installed again while the application runs is new too, until it closes (BUG-023-01). The store
/// is touched on the pool only, one operation after another. Members are called on the UI thread.
/// </summary>
public sealed class NewPrograms
{
    private readonly ISeenProgramsStore _store;
    private readonly Task<HashSet<string>?> _previous;
    private HashSet<string>? _saved;
    private HashSet<ProgramId> _found = [];
    private readonly Dictionary<ProgramId, string> _present = []; // installed during this run → its source
    private readonly HashSet<ProgramId> _removed = [];
    private readonly HashSet<ProgramId> _returned = [];

    public NewPrograms(ISeenProgramsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _previous = Task.Run(() => store.Load() is { } ids ? new HashSet<string>(ids, StringComparer.Ordinal) : null);
    }

    /// <summary>Completes when the previous list is read.</summary>
    public Task Loaded => _previous;

    /// <summary>The last write (for tests).</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    /// <summary>The programs of the snapshot that the previous run did not see, and those installed again during this run. Empty until the previous list is read and while the
    /// first sources are loading (ids may still merge then).</summary>
    public IReadOnlySet<ProgramId> Observe(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!_previous.IsCompletedSuccessfully || snapshot.Programs.IsEmpty || snapshot.Sources.Count == 0
            || snapshot.Sources.Values.Any(s => s.State == SourceState.Loading))
        {
            return _found;
        }

        var previous = _previous.Result;
        var installed = snapshot.Programs.Where(IsInstalled).ToList();
        TrackReturns(installed, snapshot);
        _found = [.. installed.Where(p => _returned.Contains(p.Id) || previous?.Contains(p.Id.Value) == false).Select(p => p.Id)];
        Remember(installed, previous, complete: snapshot.Sources.Values.All(s => s.State == SourceState.Loaded));
        return _found;
    }

    /// <summary>A dead entry, or a game a launcher only remembers ("Steam App N"), is not installed: remembered as seen, it would
    /// never be new when it is installed again under the same id.</summary>
    private static bool IsInstalled(InstalledProgram program) =>
        (program.Traits & ProgramTraits.Broken) == 0
        && !(program.Data.LauncherRole == LauncherRole.Game && program.Data.InstallLocation is null);

    /// <summary>Only a source that was read in full can say that a program is gone: a failed or partly read one says nothing.</summary>
    private void TrackReturns(List<InstalledProgram> installed, CatalogSnapshot snapshot)
    {
        var now = installed.Select(p => p.Id).ToHashSet();
        var gone = _present
            .Where(p => !now.Contains(p.Key) && snapshot.Sources.TryGetValue(p.Value, out var source) && source.State == SourceState.Loaded)
            .Select(p => p.Key)
            .ToList();
        foreach (var id in gone)
        {
            _present.Remove(id);
            _removed.Add(id);
        }

        foreach (var program in installed)
        {
            _present[program.Id] = program.SourceId;
            if (_removed.Remove(program.Id))
            {
                _returned.Add(program.Id);
            }
        }
    }

    private void Remember(List<InstalledProgram> installed, HashSet<string>? previous, bool complete)
    {
        var known = _saved ?? previous;
        // Without an earlier list a partial one must not become the reference: the rest would be "new" at the next start.
        if (!complete && known is null)
        {
            return;
        }

        var ids = new HashSet<string>(installed.Select(p => p.Id.Value), StringComparer.Ordinal);
        if (!complete)
        {
            ids.UnionWith(known!); // a source that failed this time has not uninstalled its programs
        }

        if (_saved is not null && _saved.SetEquals(ids))
        {
            return;
        }

        _saved = ids;
        string[] copy = [.. ids];
        Saving = Saving.ContinueWith(_ => _store.Save(copy), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
