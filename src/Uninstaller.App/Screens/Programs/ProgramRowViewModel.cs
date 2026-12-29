using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Media;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>
/// One row of the list. Lives as long as the program is in the catalog: a new snapshot updates it in place (<see cref="Update"/>),
/// so the control keeps the same container (F-022 FR-10). Texts are computed once per change, not per render.
/// </summary>
public sealed partial class ProgramRowViewModel : ObservableObject
{
    private readonly ILocalizer _l;
    private readonly BatchChecks? _checks;
    private (CultureInfo Culture, byte[] Name, byte[] Publisher)? _sortKeys;

    [ObservableProperty]
    private ImageSource? _icon;

    public ProgramRowViewModel(InstalledProgram program, ILocalizer l, BatchChecks? checks = null)
    {
        _checks = checks;
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(l);
        _l = l;
        Program = program;
        Id = program.Id;
        (Name, Publisher, SortSize) = (program.DisplayName, PublisherOf(program.Data), ToSortSize(program.Data));
        (Letter, TileIndex) = PlaceholderTile.For(Name);
        Badges = RowFormatter.Badges(program.Traits, l);
        SizeText = RowFormatter.Size(program.Data, l);
        InstallDateText = RowFormatter.Date(program.Data, l);
    }

    /// <summary>F-076: the check box of the multi-select mode is shown.</summary>
    public bool IsCheckVisible => _checks?.IsMultiSelect == true;

    /// <summary>F-076 FR-1: checked in the multi-select mode. A refused check (S-15, limit, busy) stays off; the reason is <see cref="CheckTip"/>.</summary>
    public bool IsChecked
    {
        get => _checks?.IsChecked(Id) == true;
        set
        {
            _checks?.SetChecked(Program, value);
            OnPropertyChanged();
        }
    }

    /// <summary>F-076 FR-2: why the program cannot be checked; null if it can (or already is).</summary>
    public string? CheckTip => _checks?.TipFor(Program);

    public bool CanCheck => CheckTip is null;

    /// <summary>The state of the batch selection changed: the check box is read again.</summary>
    internal void RefreshCheck()
    {
        OnPropertyChanged(nameof(IsCheckVisible));
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(CheckTip));
        OnPropertyChanged(nameof(CanCheck));
    }

    /// <summary>Pixel size of the loaded <see cref="Icon"/> (0 — none yet): a request for the same size is not repeated.</summary>
    internal int IconPixelSize { get; set; }

    public InstalledProgram Program { get; private set; }

    public ProgramId Id { get; }

    public string Name { get; private set; }

    /// <summary>null — the second line is collapsed; the row height does not change.</summary>
    public string? Publisher { get; private set; }

    public IReadOnlyList<RowBadge> Badges { get; private set; }

    public string SizeText { get; private set; }

    public string InstallDateText { get; private set; }

    /// <summary>P-102: the disk letter of the pill next to the size; null — no pill (one disk in the catalog, or the folder is unknown).</summary>
    public string? DriveLabel { get; private set; }

    public string? DriveTip => DriveLabel is null ? null : string.Format(_l.Culture, _l["Programs.Drive.Tip"], DriveLabel);

    internal void ShowDrive(bool show)
    {
        var label = show ? DriveLabels.Of(Program.Data) : null;
        if (label != DriveLabel)
        {
            DriveLabel = label;
            OnPropertyChanged(nameof(DriveLabel));
            OnPropertyChanged(nameof(DriveTip));
        }
    }

    public string Letter { get; private set; }

    public int TileIndex { get; private set; }

    /// <summary>Known size for sorting and the total; null while measuring or unknown (F-024 FR-11).</summary>
    public long? SortSize { get; private set; }

    public DateOnly? SortDate => Program.Data.InstallDate;

    /// <summary>The data an icon is chosen by changed (F-021 FR-9): the view asks for the icon again.</summary>
    public event EventHandler? IconSourceChanged;

    /// <summary>Takes the new state of the same program (same id).</summary>
    public void Update(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Id != Id)
        {
            throw new ArgumentException("A row never changes its program id.", nameof(program));
        }

        var iconChanged = Program.Data.DisplayIcon != program.Data.DisplayIcon || Program.Data.LogoPath != program.Data.LogoPath
            || Program.Data.UninstallString != program.Data.UninstallString || Program.Data.InstallLocation != program.Data.InstallLocation
            || Program.Data.Version != program.Data.Version;
        Program = program;
        Name = program.DisplayName;
        Publisher = PublisherOf(program.Data);
        SortSize = ToSortSize(program.Data);
        (Letter, TileIndex) = PlaceholderTile.For(Name);
        _sortKeys = null;
        RefreshTexts();
        OnPropertyChanged(string.Empty);
        if (iconChanged)
        {
            Icon = null;
            IconPixelSize = 0;
            IconSourceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Language change: the localized texts are rebuilt.</summary>
    public void RefreshTexts()
    {
        Badges = RowFormatter.Badges(Program.Traits, _l);
        SizeText = RowFormatter.Size(Program.Data, _l);
        InstallDateText = RowFormatter.Date(Program.Data, _l);
        OnPropertyChanged(nameof(Badges));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(InstallDateText));
        OnPropertyChanged(nameof(DriveTip));
    }

    /// <summary>Collation keys of the name and publisher for the culture (computed once; sorting then compares bytes, not strings).</summary>
    internal (byte[] Name, byte[] Publisher) SortKeys(CultureInfo culture)
    {
        if (_sortKeys is not { } keys || !ReferenceEquals(keys.Culture, culture))
        {
            var compare = culture.CompareInfo;
            keys = (culture, compare.GetSortKey(Name, CompareOptions.IgnoreCase).KeyData, Publisher is null ? [] : compare.GetSortKey(Publisher, CompareOptions.IgnoreCase).KeyData);
            _sortKeys = keys;
        }

        return (keys.Name, keys.Publisher);
    }

    private static string? PublisherOf(ProgramData data) => string.IsNullOrWhiteSpace(data.Publisher) ? null : data.Publisher;

    private static long? ToSortSize(ProgramData data) =>
        data.SizeState != SizeState.Calculating && data.SizeBytes is >= 0 ? data.SizeBytes : null;
}
