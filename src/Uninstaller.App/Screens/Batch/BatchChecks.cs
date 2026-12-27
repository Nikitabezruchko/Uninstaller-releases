using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Batch;

/// <summary>
/// F-076 FR-1, FR-2: the multi-select mode of the programs list and the programs checked in it. A thin App layer over the pure
/// <see cref="BatchSelection"/> (Core): it adds the mode, the localized reasons of a refusal and the change notification.
/// UI thread only. The list's single selection (F-022 FR-9) is not touched.
/// </summary>
public sealed class BatchChecks
{
    private readonly ILocalizer _l;
    private readonly BatchSelection _selection;

    public BatchChecks(ILocalizer l, int limit = BatchSelection.DefaultLimit)
    {
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _selection = new BatchSelection(limit);
    }

    public bool IsMultiSelect { get; private set; }

    /// <summary>"A scenario of F-054 or another batch is running" — set by the batch coordinator.</summary>
    public Func<bool> IsBusy { get; set; } = () => false;

    /// <summary>The visible rows in their order — the order of the queue (F-076 FR-4); set by the programs screen.</summary>
    public Func<IReadOnlyList<InstalledProgram>> ListOrder { get; set; } = () => [];

    public int Count => _selection.Count;

    public int Limit => _selection.Limit;

    public IReadOnlyCollection<InstalledProgram> Selected => _selection.Selected;

    public event EventHandler? Changed;

    /// <summary>Turning the mode off drops every check.</summary>
    public void SetMode(bool on)
    {
        if (IsMultiSelect == on)
        {
            return;
        }

        IsMultiSelect = on;
        if (!on)
        {
            _selection.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsChecked(ProgramId id) => _selection.Contains(id);

    /// <summary>null — the program can be checked (or already is); otherwise the reason, to show as a tooltip.</summary>
    public string? TipFor(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return _selection.CanAdd(program, IsBusy()) is { } refusal ? Text(refusal) : null;
    }

    /// <summary>Checks or unchecks the program. Returns the tooltip text of a refusal; nothing changes then.</summary>
    public string? SetChecked(InstalledProgram program, bool value)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (!IsMultiSelect)
        {
            return null;
        }

        string? refusal = null;
        if (value)
        {
            refusal = _selection.TryAdd(program, IsBusy()) is { } r ? Text(r) : null;
        }
        else if (!_selection.Remove(program.Id))
        {
            return null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return refusal;
    }

    /// <summary>Ctrl+A: the visible rows only; whatever cannot be checked is left out; the limit stops the rest.</summary>
    public int SelectVisible(IEnumerable<InstalledProgram> visible)
    {
        if (!IsMultiSelect)
        {
            return 0;
        }

        var added = _selection.SelectVisible(visible, IsBusy());
        Changed?.Invoke(this, EventArgs.Empty);
        return added;
    }

    public void Clear()
    {
        if (_selection.Count == 0)
        {
            return;
        }

        _selection.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>F-076 FR-4: the visible checked programs in the order of the list, then the checked ones the search or category hides.</summary>
    public IReadOnlyList<InstalledProgram> BuildQueue()
    {
        var ordered = _selection.BuildQueue(ListOrder());
        var seen = ordered.Select(p => p.Id).ToHashSet();
        return [.. ordered, .. _selection.Selected.Where(p => !seen.Contains(p.Id))];
    }

    private string Text(BatchRefusal refusal) =>
        refusal == BatchRefusal.LimitReached ? _l.Format("Batch.Refusal.LimitReached", Limit) : _l[$"Batch.Refusal.{refusal}"];
}
