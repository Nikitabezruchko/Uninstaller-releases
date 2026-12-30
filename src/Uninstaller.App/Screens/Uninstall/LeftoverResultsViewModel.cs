using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>A line of the results list: a section header, a group header or a finding.</summary>
public abstract class ResultItem : ObservableObject;

/// <summary>The header of an additional target (F-059 FR-3) or of a program of a batch (F-076 FR-5).</summary>
public sealed class ResultSectionItem(string title, string note, RemovalTarget? owner = null) : ResultItem
{
    public string Title { get; } = title;

    public string Note { get; } = note;

    /// <summary>The target of the section: the header stands only above a group of this very target (F-069 FR-9).</summary>
    public RemovalTarget? Owner { get; } = owner;
}

public sealed partial class ResultGroupItem(RemovalTarget? owner, FindingGroup group, string title) : ResultItem
{
    [ObservableProperty]
    private bool _isCollapsed;

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private bool _canToggle;

    private bool? _isChecked = false;

    /// <summary>null for the "Skipped" group, which is shared by all targets.</summary>
    public RemovalTarget? Owner { get; } = owner;

    public FindingGroup Group { get; } = group;

    public string Title { get; } = title;

    /// <summary>F-071 FR-7: the constant warning of the "Saves" group (empty for other groups).</summary>
    public string Notice { get; init; } = string.Empty;

    public bool HasNotice => Notice.Length > 0;

    public bool HasCheckBox => Group != FindingGroup.Skipped;

    public List<ResultRow> Rows { get; } = [];

    /// <summary>All / part (null) / none of the visible selectable rows.</summary>
    public bool? IsChecked => _isChecked;

    internal void SetState(bool? value)
    {
        _isChecked = value;
        // Always raised: a click has already changed the check box on screen, it must show the model again.
        OnPropertyChanged(nameof(IsChecked));
    }
}

public sealed class ResultRow : ResultItem
{
    public ResultRow(Finding finding, FindingId id, ILocalizer l, ResultPathActions? pathActions = null)
    {
        Finding = finding;
        Id = id;
        Name = FindingText.Name(finding.Target, l);
        Symbol = FindingText.Symbol(finding.Target);
        PathTarget = finding.Target as FileSystemTarget;
        PathActions = IsFile ? pathActions : null;
        SizeText = IsFile && finding.SizeBytes is { } size ? l.FormatSize(size) : RowFormatter.Unknown;
        if (finding.SkipReason is { } skip)
        {
            Reason = FindingText.Skip(skip, l);
            ReasonTip = Reason;
        }
        else
        {
            var strongest = finding.Evidence.First(e => e.Confidence == finding.Confidence);
            Reason = FindingText.Evidence(strongest, l);
            ReasonTip = string.Join(Environment.NewLine, finding.Evidence.Select(e => FindingText.Evidence(e, l)));
            ConfidenceText = l[$"Results.Confidence.{finding.Confidence}"];
        }
    }

    public Finding Finding { get; }

    public FindingId Id { get; }

    /// <summary>The full path or key; the view cuts it in the middle.</summary>
    public string Name { get; }

    public SymbolRegular Symbol { get; }

    public bool IsFile => PathTarget is not null;

    public FileSystemTarget? PathTarget { get; }

    public ResultPathActions? PathActions { get; }

    public bool HasPathActions => PathActions is not null;

    public string SizeText { get; }

    public string Reason { get; }

    public string ReasonTip { get; }

    public string? ConfidenceText { get; }

    public Confidence Confidence => Finding.Confidence;

    public bool IsSkipped => Finding.SkipReason is not null;

    public bool IsSelectable => Finding.IsSelectable;

    /// <summary>Why the box is disabled, or what of a folder/key stays; null — nothing to say.</summary>
    public string? Note { get; private set; }

    public string? NoteTip { get; private set; }

    public bool IsChecked { get; private set; }

    public bool IsVisible { get; internal set; } = true;

    public bool CanToggle { get; private set; }

    internal ResultRow? Parent { get; set; }

    /// <summary>One past the last descendant in the pre-order list of rows.</summary>
    internal int End { get; set; }

    internal int Index { get; set; }

    /// <summary>Removing this folder/key removes what is inside it: every plan but "only if empty" (F-082 S-10).</summary>
    internal bool Covers => IsSelectable
        && Finding.Target is FileSystemTarget { IsDirectory: true } or RegistryKeyTarget
        && Finding.Contents?.Mode != ContentMode.IfEmpty;

    internal void SetChecked(bool value)
    {
        IsChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    internal void SetState(bool canToggle, string? note, string? noteTip)
    {
        CanToggle = canToggle;
        Note = note;
        NoteTip = noteTip;
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(NoteTip));
    }
}

/// <summary>
/// F-059: what the search found, and what the user marks for removal. The invariant of the screen (safety): what is removed is
/// exactly what is shown as checked. A checked folder/key therefore means that every selectable finding inside it is checked and
/// visible; unchecking or hiding one of them unchecks the folder. The default selection of the search can only be narrowed by it.
/// </summary>
public sealed partial class LeftoverResultsViewModel : ObservableObject
{
    private const int MaxListedExclusions = 10;

    private readonly ILocalizer _l;
    private readonly ResultRow[] _rows;
    private readonly bool _useQuarantine;
    private readonly bool _isBatch;
    private readonly List<ResultSectionItem?> _sections = [];
    private readonly List<ResultGroupItem> _groups = [];
    private bool _showLowConfidence;

    [ObservableProperty]
    private string _selectionText = string.Empty;

    [ObservableProperty]
    private string _removeText = string.Empty;

    [ObservableProperty]
    private string? _hiddenText;

    /// <summary>BUG-059-01: every finding is hidden as low-confidence; the screen shows a card instead of an empty list.</summary>
    [ObservableProperty]
    private bool _isAllHidden;

    [ObservableProperty]
    private string _allHiddenText = string.Empty;

    [ObservableProperty]
    private string _freedNowText = string.Empty;

    [ObservableProperty]
    private string _freedLaterText = string.Empty;

    /// <summary>True after a decision or when the workflow is over: the commands do nothing.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(DeclineCommand), nameof(ToggleCommand), nameof(ShowHiddenCommand))]
    private bool _isClosed;

    /// <param name="batch">F-076 FR-5: the programs of a batch in the order of the queue; each gets its own header. null — one program.</param>
    public LeftoverResultsViewModel(
        WorkflowScan scan, string programName, Func<ProgramId, string> nameOf, bool showLowConfidence, ILocalizer l,
        bool useFileQuarantine = true, bool showOtherPrograms = false, IReadOnlyList<ProgramId>? batch = null, ResultPathActions? pathActions = null)
    {
        _useQuarantine = useFileQuarantine;
        _isBatch = batch is not null;
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(nameOf);
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _showLowConfidence = showLowConfidence;
        Subtitle = programName;
        _rows = [.. scan.ShownFor(showOtherPrograms).Select((id, i) => new ResultRow(scan.All[id.Value], id, l, pathActions) { Index = i })];
        Link();
        foreach (var row in _rows)
        {
            row.SetChecked(scan.DefaultSelection.Contains(row.Id) && row.IsSelectable);
        }

        Title = l.Format("Results.Title", _rows.Count(r => r.IsSelectable));
        var unchecked_ = scan.Result.UncheckedGroups.IsDefault ? [] : scan.Result.UncheckedGroups;
        if (scan.Result.Status == ScanStatus.Incomplete)
        {
            IncompleteText = unchecked_.IsEmpty
                ? l["Results.Incomplete"]
                : l.Format("Results.IncompleteGroups", string.Join(", ", unchecked_.Select(g => l[$"Enum.FindingGroup.{g}"])));
        }

        BuildGroups(nameOf, batch);
        ApplyVisibility();
        NarrowDefaults();
        Rebuild();
        Refresh();
    }

    /// <summary>"Remove selected": the ids of the visible checked findings. Raised once.</summary>
    public event Action<IReadOnlySet<FindingId>>? RemoveRequested;

    /// <summary>"Keep the leftovers" (and "Done" of the empty screen). Raised once.</summary>
    public event Action? DeclineRequested;

    public string Title { get; }

    public string Subtitle { get; }

    public string? IncompleteText { get; }

    public bool IsEmpty => _rows.Length == 0;

    public bool ShowEmptyMessage => IsEmpty && IncompleteText is null;

    public RangeObservableCollection<ResultItem> Items { get; } = [];

    public IReadOnlyList<ResultRow> Rows => _rows;

    public IReadOnlyList<ResultGroupItem> Groups => _groups;

    /// <summary>The switch of this screen only; the setting is not saved (F-059 FR-8).</summary>
    public bool ShowLowConfidence
    {
        get => _showLowConfidence;
        set
        {
            if (IsClosed)
            {
                OnPropertyChanged(); // puts the switch back
                return;
            }

            if (!SetProperty(ref _showLowConfidence, value))
            {
                return;
            }

            ApplyVisibility();
            Rebuild();
            Refresh();
        }
    }

    /// <summary>The check box of a row or of a group header.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleItems))]
    private void Toggle(ResultItem? item)
    {
        if (IsClosed)
        {
            return;
        }

        switch (item)
        {
            case ResultRow { CanToggle: true } row:
                Set(row, !row.IsChecked);
                break;
            case ResultRow row:
                row.SetChecked(row.IsChecked); // puts the box back
                return;
            case ResultGroupItem { HasCheckBox: true } group:
                var toggleable = group.Rows.Where(r => r.CanToggle).ToList();
                var check = toggleable.Any(r => !r.IsChecked);
                foreach (var row in toggleable)
                {
                    Set(row, check);
                }

                break;
            default:
                return;
        }

        Refresh();
    }

    [RelayCommand]
    private void ToggleCollapse(ResultGroupItem? group)
    {
        if (group is null)
        {
            return;
        }

        group.IsCollapsed = !group.IsCollapsed;
        Rebuild();
    }

    // After the decision the boxes are frozen: what is on screen stays what was sent.
    private bool CanToggleItems(ResultItem? item) => !IsClosed;

    private bool CanRemove() => !IsClosed && _rows.Any(IsChosen);

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        if (!CanRemove())
        {
            return;
        }

        var selection = _rows.Where(IsChosen).Select(r => r.Id).ToHashSet();
        IsClosed = true;
        RemoveRequested?.Invoke(selection);
    }

    private bool CanDecline() => !IsClosed;

    [RelayCommand(CanExecute = nameof(CanDecline))]
    private void Decline()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        DeclineRequested?.Invoke();
    }

    private bool CanShowHidden() => !IsClosed;

    /// <summary>The card of the hidden findings: the switch of this screen, on. Nothing gets marked and no setting is saved.</summary>
    [RelayCommand(CanExecute = nameof(CanShowHidden))]
    private void ShowHidden() => ShowLowConfidence = true;

    private static bool IsChosen(ResultRow row) => row is { IsChecked: true, IsVisible: true, IsSelectable: true };

    /// <summary>The tree of the findings: parents and pre-order ranges. What is inside a hidden finding belongs to the nearest shown one.</summary>
    private void Link()
    {
        var rows = new Dictionary<Finding, ResultRow>(_rows.Select(r => KeyValuePair.Create(r.Finding, r)), ReferenceEqualityComparer.Instance);
        for (var i = _rows.Length - 1; i >= 0; i--)
        {
            var row = _rows[i];
            row.End = i + 1;
            var inside = new Stack<Finding>(row.Finding.Children);
            while (inside.TryPop(out var child))
            {
                if (rows.TryGetValue(child, out var childRow))
                {
                    childRow.Parent = row;
                    row.End = Math.Max(row.End, childRow.End);
                    continue;
                }

                foreach (var inner in child.Children)
                {
                    inside.Push(inner);
                }
            }
        }
    }

    private IEnumerable<ResultRow> Below(ResultRow row)
    {
        for (var i = row.Index + 1; i < row.End; i++)
        {
            yield return _rows[i];
        }
    }

    // Checking: the row and everything inside it. Unchecking: also every folder/key above that would take it along.
    private void Set(ResultRow row, bool value)
    {
        row.SetChecked(value);
        if (row.Covers)
        {
            foreach (var inner in Below(row))
            {
                // P-57 safety O-1: ticking a covering folder never ticks saves the user unticked (S-11); a saves row is ticked by its own box.
                var keepsSaves = value && row.Finding.Group != FindingGroup.Saves && inner.Finding.Group == FindingGroup.Saves;
                if (inner.IsSelectable && inner.IsVisible && !keepsSaves)
                {
                    inner.SetChecked(value);
                }
            }
        }

        if (value)
        {
            // P-58 safety S1-1: a covering row that would take an UNTICKED saves row along stays unticked (as NarrowDefaults does).
            foreach (var covering in Below(row).Prepend(row).Where(r => r.Covers && r.Finding.Group != FindingGroup.Saves))
            {
                if (Below(covering).Any(r => r is { IsSelectable: true, IsVisible: true, IsChecked: false } && r.Finding.Group == FindingGroup.Saves))
                {
                    covering.SetChecked(false);
                }
            }
        }

        if (!value)
        {
            UncheckAbove(row);
        }
    }

    private static void UncheckAbove(ResultRow row)
    {
        for (var parent = row.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Covers && parent.IsChecked)
            {
                parent.SetChecked(false);
            }
        }
    }

    private void ApplyVisibility()
    {
        var hidden = 0;
        foreach (var row in _rows)
        {
            row.IsVisible = _showLowConfidence || !row.IsSelectable || row.Confidence != Confidence.Low;
            if (!row.IsVisible)
            {
                hidden++;
                row.SetChecked(false); // hidden is not selected, and neither is a folder that would take it along
                UncheckAbove(row);
            }
        }

        HiddenText = hidden == 0 ? null : _l.Format("Results.HiddenLow", hidden);
        IsAllHidden = hidden > 0 && hidden == _rows.Length;
        AllHiddenText = IsAllHidden ? _l.Plural(_isBatch ? "Results.AllHidden.TextBatch" : "Results.AllHidden.Text", hidden) : string.Empty;

        // Bottom-up: does a row have a hidden selectable finding below it?
        var hiddenBelow = new bool[_rows.Length];
        for (var i = _rows.Length - 1; i >= 0; i--)
        {
            var row = _rows[i];
            var blocked = row.Covers && hiddenBelow[i];
            var (note, tip) = blocked ? (_l["Results.Note.HiddenInside"], null) : Kept(row.Finding);
            row.SetState(row.IsSelectable && row.IsVisible && !blocked, note, tip);
            if (row.Parent is { } parent && (hiddenBelow[i] || (row.IsSelectable && !row.IsVisible)))
            {
                hiddenBelow[parent.Index] = true;
            }
        }
    }

    // A folder/key with an unchecked finding inside starts unchecked (bottom-up, so it propagates).
    private void NarrowDefaults()
    {
        var uncheckedBelow = new bool[_rows.Length];
        for (var i = _rows.Length - 1; i >= 0; i--)
        {
            var row = _rows[i];
            if (row.Covers && uncheckedBelow[i] && row.IsChecked)
            {
                row.SetChecked(false);
            }

            if (row.Parent is { } parent && (uncheckedBelow[i] || (row.IsSelectable && !row.IsChecked)))
            {
                uncheckedBelow[parent.Index] = true;
            }
        }
    }

    /// <summary>What of a folder/key stays although it is marked. P-12 safety O-5: an entry whose target is the holder itself (an
    /// element that could not be named or read) is "something inside it", never "the whole folder is excluded".</summary>
    private (string? Note, string? Tip) Kept(Finding finding)
    {
        // BUG-049-03: nothing of it stays, whatever the names inside say.
        if (finding.Contents is { TakesEverything: true })
        {
            return (_l["Results.Note.WholeFolder"], _l["Results.Note.WholeFolderTip"]);
        }

        if (finding.SkipReason is not null || finding.Contents is not { Excluded.IsEmpty: false } plan)
        {
            return (null, null);
        }

        var lines = plan.Excluded.Take(MaxListedExclusions).Select(e =>
            e.Reason == ExclusionReason.Inaccessible || e.Target == finding.Target
                ? _l.Format("Results.Kept.Unchecked", FindingText.Name(e.Target, _l))
                : _l.Format("Results.Kept.Item", FindingText.Name(e.Target, _l), _l[$"Results.Exclusion.{e.Reason}"])).ToList();
        if (plan.Excluded.Length > MaxListedExclusions)
        {
            lines.Add(_l.Format("Results.Kept.More", plan.Excluded.Length - MaxListedExclusions));
        }

        return (_l["Results.Note.PartKept"], string.Join(Environment.NewLine, lines));
    }

    private void BuildGroups(Func<ProgramId, string> nameOf, IReadOnlyList<ProgramId>? batch)
    {
        var selectable = _rows.Where(r => !r.IsSkipped).ToList();
        var owners = selectable.Select(r => r.Finding.Owner).Distinct()
            .OrderBy(o => o.IsAdditional)
            .ThenBy(o => batch?.TakeWhile(id => id != o.Program).Count() ?? 0)
            .ThenBy(o => nameOf(o.Program), StringComparer.Create(_l.Culture, ignoreCase: true));
        foreach (var owner in owners)
        {
            var section = owner.IsAdditional ? new ResultSectionItem(nameOf(owner.Program), _l["Results.AdditionalNote"], owner)
                : batch is not null ? new ResultSectionItem(nameOf(owner.Program), string.Empty, owner) : null;
            foreach (var group in selectable.Where(r => ReferenceEquals(r.Finding.Owner, owner)).GroupBy(r => r.Finding.Group).OrderBy(g => g.Key))
            {
                AddGroup(section, owner, group.Key, group);
                section = null; // the header stands before the first group only
            }
        }

        var skipped = _rows.Where(r => r.IsSkipped).ToList();
        if (skipped.Count > 0)
        {
            AddGroup(null, null, FindingGroup.Skipped, skipped);
        }
    }

    private void AddGroup(ResultSectionItem? section, RemovalTarget? owner, FindingGroup group, IEnumerable<ResultRow> rows)
    {
        var item = new ResultGroupItem(owner, group, _l[$"Enum.FindingGroup.{group}"])
        {
            Notice = group == FindingGroup.Saves ? _l["Results.Saves.Warning"] : string.Empty,
        };
        item.Rows.AddRange(rows);
        _sections.Add(section);
        _groups.Add(item);
    }

    private void Rebuild()
    {
        var items = new List<ResultItem>(_rows.Length + (2 * _groups.Count));
        for (var i = 0; i < _groups.Count; i++)
        {
            var group = _groups[i];
            var visible = group.Rows.Where(r => r.IsVisible).ToList();
            if (_sections[i] is { } section)
            {
                items.Add(section);
            }

            if (visible.Count == 0)
            {
                continue;
            }

            items.Add(group);
            if (!group.IsCollapsed)
            {
                items.AddRange(visible);
            }
        }

        // A section header whose groups are all hidden is not shown; the shared "Skipped" group is nobody's (F-069 FR-9, AC-10).
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is ResultSectionItem section && (i == items.Count - 1 || items[i + 1] is not ResultGroupItem next || !ReferenceEquals(next.Owner, section.Owner)))
            {
                items.RemoveAt(i);
            }
        }

        Items.ReplaceAll(items);
    }

    // The counters, the group boxes and the bottom bar.
    private void Refresh()
    {
        foreach (var group in _groups)
        {
            int visible = 0, chosen = 0, chosenToggleable = 0, toggleable = 0;
            foreach (var row in group.Rows)
            {
                if (!row.IsVisible)
                {
                    continue;
                }

                visible++;
                chosen += IsChosen(row) ? 1 : 0;
                if (row.CanToggle)
                {
                    toggleable++;
                    chosenToggleable += IsChosen(row) ? 1 : 0;
                }
            }

            group.CountText = group.HasCheckBox ? _l.Format("Results.GroupCount", chosen, visible) : visible.ToString(_l.Culture);
            group.CanToggle = group.HasCheckBox && toggleable > 0;
            group.SetState(chosenToggleable == 0 ? false : chosenToggleable == toggleable ? true : null);
        }

        var count = 0;
        long bytes = 0;
        var countedUntil = 0; // a file inside a chosen folder is part of the folder's size
        foreach (var row in _rows)
        {
            if (!IsChosen(row))
            {
                continue;
            }

            count++;
            if (row.IsFile && row.Index >= countedUntil)
            {
                bytes += row.Finding.SizeBytes ?? 0;
                if (row.Covers && row.Finding.SizeBytes is not null) // unknown size: count what is inside
                {
                    countedUntil = row.End;
                }
            }
        }

        SelectionText = _l.Format("Results.Selected", count, _l.FormatSize(bytes));
        // F-060 FR-1/FR-3: the estimates of the default mode (quarantine) follow every change of the selection. They never change it.
        var estimates = SpaceEstimator.ForQuarantine([.. _rows.Where(IsChosen).Select(r => r.Finding)]);
        if (!_useQuarantine)
        {
            // P-77: nothing waits for a purge - what is chosen is freed at once.
            estimates = new(estimates.AfterPurge, SpaceFigure.Zero);
        }

        FreedNowText = _l.Format("Results.FreedNow", SpaceText.Format(estimates.Now, _l));
        FreedLaterText = _l.Format("Results.FreedLater", SpaceText.Format(estimates.AfterPurge, _l));
        RemoveText = _l.Format("Results.Remove", count);
        RemoveCommand.NotifyCanExecuteChanged();
    }
}
