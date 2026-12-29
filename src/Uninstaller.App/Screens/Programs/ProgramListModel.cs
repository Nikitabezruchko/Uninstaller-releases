using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

public enum ProgramsViewState
{
    Loading,
    Ready,
    Empty,
    NoMatches,
    CategoryEmpty,
    Error,
}

/// <summary>What <see cref="ProgramListModel"/> did to the collection (tests, diagnostics).</summary>
public sealed record ApplyResult(int Inserted, int Removed, int Moved, bool Reset);

/// <summary>
/// The list without WPF: rows by program id, filter + sort, and a minimal edit of the visible collection. A new snapshot is applied as a
/// diff against the previous applied one (<see cref="CatalogDiff"/> is robust to skipped snapshots); rows of unchanged programs keep their
/// instance (F-022 FR-10). UI thread only.
/// </summary>
public sealed class ProgramListModel(ILocalizer l, Batch.BatchChecks? checks = null)
{
    /// <summary>More inserts plus moves than this: one Reset is cheaper than many single notifications.</summary>
    public const int ResetThreshold = 64;

    private readonly Dictionary<string, ProgramRowViewModel> _rows = new(StringComparer.Ordinal);
    private CatalogSnapshot _applied = CatalogSnapshot.Empty;

    public RangeObservableCollection<ProgramRowViewModel> Rows { get; } = [];

    /// <summary>All programs of the catalog (rows exist for every one; what is visible is decided by the query, F-023), before the query.</summary>
    public int CatalogCount => _rows.Count;

    public ProgramRowViewModel? Find(ProgramId id) => _rows.GetValueOrDefault(id.Value);

    public static ProgramsViewState StateOf(CatalogSnapshot snapshot, int catalogCount, int visibleCount)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Version == 0)
        {
            return ProgramsViewState.Loading;
        }

        if (catalogCount == 0)
        {
            if (snapshot.Sources.Values.Any(s => s.State == SourceState.Loading))
            {
                return ProgramsViewState.Loading;
            }

            return snapshot.Sources.TryGetValue("registry", out var registry) && registry.State == SourceState.Failed
                ? ProgramsViewState.Error
                : ProgramsViewState.Empty;
        }

        return visibleCount == 0 ? ProgramsViewState.NoMatches : ProgramsViewState.Ready;
    }

    public ApplyResult Apply(CatalogSnapshot snapshot, ProgramQuery query)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(query);
        var diff = CatalogDiff.Between(_applied, snapshot);
        foreach (var id in diff.Removed)
        {
            _rows.Remove(id.Value);
        }

        foreach (var id in diff.Added.Concat(diff.Changed))
        {
            var program = snapshot.Find(id);
            if (program is null)
            {
                _rows.Remove(id.Value);
            }
            else if (_rows.TryGetValue(id.Value, out var row))
            {
                row.Update(program);
            }
            else
            {
                _rows[id.Value] = new ProgramRowViewModel(program, l, checks);
            }
        }

        _applied = snapshot;

        // P-102: decided over the whole catalog, not the visible rows, so a search or a category never makes the marks come and go.
        var severalDrives = DriveLabels.AreSeveral(_rows.Values.Select(r => r.Program));
        foreach (var row in _rows.Values)
        {
            row.ShowDrive(severalDrives);
        }

        return Requery(query);
    }

    /// <summary>A new query (text, sorting, language) over the rows already built.</summary>
    public ApplyResult Requery(ProgramQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var culture = l.Culture;
        var words = query.Words;
        var desired = new List<ProgramRowViewModel>(_rows.Count);
        foreach (var row in _rows.Values)
        {
            if ((query.Category is null || query.Category(row.Program)) && (words.Count == 0 || ProgramFilter.Matches(row.Program, words, culture.CompareInfo)))
            {
                desired.Add(row);
            }
        }

        desired.Sort(new ProgramSorter(culture, query.Sort));
        return Reconcile(Rows, desired);
    }

    /// <summary>Language change: row texts are rebuilt (the caller then runs <see cref="Requery"/>).</summary>
    public void RefreshTexts()
    {
        foreach (var row in _rows.Values)
        {
            row.RefreshTexts();
        }
    }

    /// <summary>Makes <paramref name="rows"/> equal to <paramref name="desired"/> by removals first, then single inserts/moves; a mass change is one Reset.</summary>
    internal static ApplyResult Reconcile(RangeObservableCollection<ProgramRowViewModel> rows, List<ProgramRowViewModel> desired)
    {
        var wanted = new HashSet<ProgramRowViewModel>(desired);
        var removed = 0;
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(rows[i]))
            {
                rows.RemoveAt(i);
                removed++;
            }
        }

        var present = new HashSet<ProgramRowViewModel>(rows);
        var inserted = desired.Count(r => !present.Contains(r));
        if (rows.Count == 0 || inserted > ResetThreshold)
        {
            rows.ReplaceAll(desired);
            return new ApplyResult(inserted, removed, 0, true);
        }

        var moved = 0;
        for (var i = 0; i < desired.Count; i++)
        {
            var row = desired[i];
            if (i < rows.Count && ReferenceEquals(rows[i], row))
            {
                continue;
            }

            if (present.Contains(row))
            {
                var from = IndexOf(rows, row, i + 1);
                if (++moved + inserted > ResetThreshold)
                {
                    rows.ReplaceAll(desired);
                    return new ApplyResult(inserted, removed, moved, true);
                }

                rows.Move(from, i);
            }
            else
            {
                rows.Insert(i, row);
            }
        }

        return new ApplyResult(inserted, removed, moved, false);
    }

    private static int IndexOf(RangeObservableCollection<ProgramRowViewModel> rows, ProgramRowViewModel row, int start)
    {
        for (var i = start; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], row))
            {
                return i;
            }
        }

        throw new InvalidOperationException("The row is expected below the current position.");
    }
}
