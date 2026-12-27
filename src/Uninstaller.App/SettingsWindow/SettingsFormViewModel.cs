using System.IO;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Localization;
using Uninstaller.App.Updates;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Updates;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062: the values of the settings window. Created from the snapshot <see cref="ISettingsStore.Current"/> without I/O; it outlives
/// the dialog that shows it, so that the window can be shown again after the confirmation of a folder change. Every change is saved at
/// once: switches and lists when set, the numbers when the input ends (<see cref="CommitNumbers"/>), the folder after the check of the
/// guard and the confirmation. The writes go one after another, each changing one setting.
/// </summary>
public sealed partial class SettingsFormViewModel : ObservableObject
{
    private const long OneMb = 1L << 20;
    private const long OneGb = 1L << 30;

    private static readonly HashSet<string> InputProperties =
    [
        nameof(RetentionText), nameof(LimitText), nameof(ThresholdText), nameof(SelectedThresholdUnit), nameof(FolderText),
    ];

    private readonly ISettingsStore _store;
    private readonly UpdateBannerViewModel? _updates;
    private readonly ILocalizer _l;
    private readonly IFolderPicker _picker;
    private readonly ISystemEnvironment _environment;
    private readonly SettingsSaver _saver;
    private readonly QuarantineFolderChecker _checker;
    private readonly Dictionary<string, int> _versions = [];
    private bool _reverting;
    private Task<string?>? _folderCheck;
    private string? _checkedFolder;

    public SettingsFormViewModel(
        ISettingsStore store, ILocalizer l, IOperationActivity operations, IFolderPicker picker, ISystemEnvironment environment,
        SettingsSaver saver, QuarantineFolderChecker checker, bool explorerMenuAvailable = true, UpdateBannerViewModel? updates = null)
    {
        _updates = updates;
        IsExplorerMenuAvailable = explorerMenuAvailable;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        ArgumentNullException.ThrowIfNull(operations);
        _picker = picker ?? throw new ArgumentNullException(nameof(picker));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _saver = saver ?? throw new ArgumentNullException(nameof(saver));
        _checker = checker ?? throw new ArgumentNullException(nameof(checker));

        var initial = store.Current; // the snapshot: no I/O (FR-1)
        Languages = [.. Enum.GetValues<AppLanguage>().Select(v => new SettingsOption<AppLanguage>(v, l.FormatEnum(v)))];
        Themes = [.. Enum.GetValues<AppTheme>().Select(v => new SettingsOption<AppTheme>(v, l.FormatEnum(v)))];
        ThresholdUnits =
        [
            new SettingsOption<ThresholdUnit>(ThresholdUnit.Mb, l["Settings.Unit.Mb"]),
            new SettingsOption<ThresholdUnit>(ThresholdUnit.Gb, l["Settings.Unit.Gb"]),
        ];

        _language = initial.Language;
        _theme = initial.Theme;
        _autoRefresh = initial.AutoRefresh;
        _showSystemComponents = initial.ShowSystemComponents;
        _showLowConfidence = initial.ShowLowConfidence;
        _showOtherPrograms = initial.ShowOtherPrograms;
        _silentUninstall = initial.SilentUninstall;
        _closeProcesses = initial.CloseProcesses;
        _useFileQuarantine = initial.UseFileQuarantine;
        _explorerMenuEnabled = initial.ExplorerMenuEnabled;
        _checkUpdatesAutomatically = initial.CheckUpdatesAutomatically;
        _lastUpdateCheckText = FormatLastCheck(initial.LastUpdateCheckUtc);
        _retentionText = RetentionOf(initial);
        _limitText = LimitOf(initial);
        (_thresholdText, _selectedThresholdUnit) = ThresholdOf(initial);
        _folderText = initial.QuarantineFolder;
        IsFolderEditable = !operations.IsOperationRunning; // FR-8: decided when the window opens
        Revalidate();
        _l.PropertyChanged += OnLocalizerChanged;
    }

    /// <summary>F-081: without an address or a key only the version is shown.</summary>
    public bool IsUpdateCheckAvailable => _updates?.IsConfigured == true;

    public bool HasVersion => _updates is not null;

    public string? VersionText => _updates?.VersionText;

    [ObservableProperty]
    private bool _checkUpdatesAutomatically;

    [ObservableProperty]
    private string _lastUpdateCheckText;

    [ObservableProperty]
    private string? _updateCheckResult;

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (_updates is null)
        {
            return;
        }

        UpdateCheckResult = null;
        var result = await _updates.CheckAsync(manual: true);
        UpdateCheckResult = result.Status switch
        {
            UpdateCheckStatus.Available => _l.Format("Update.Check.Available", result.Manifest!.Version.ToString()),
            UpdateCheckStatus.UpToDate or UpdateCheckStatus.Rejected => _l["Update.Check.None"],
            _ => _l["Update.Check.Failed"],
        };
        LastUpdateCheckText = FormatLastCheck(_store.Current.LastUpdateCheckUtc);
        RefreshUpdateNow();
    }

    /// <summary>Raised by "Update": the window has to close first, the progress is on the banner of the shell.</summary>
    internal event Action? UpdateRequested;

    /// <summary>The guard accepted the typed folder; the confirmation comes next (FR-6).</summary>
    internal event Action<string>? FolderApproved;

    public bool IsUpdateOffered => _updates is { IsAvailable: true } or { IsReady: true };

    private bool CanUpdateNow() => IsUpdateOffered;

    [RelayCommand(CanExecute = nameof(CanUpdateNow))]
    private async Task UpdateNowAsync()
    {
        if (CanUpdateNow())
        {
            UpdateRequested?.Invoke();
            await Pending.ConfigureAwait(true); // the typed values are written before the installation starts
            await _updates!.StartAsync();
        }
    }

    private void RefreshUpdateNow()
    {
        OnPropertyChanged(nameof(IsUpdateOffered));
        UpdateNowCommand.NotifyCanExecuteChanged();
    }

    private string FormatLastCheck(DateTimeOffset? at) => at is { } value
        ? _l.Format("Update.LastCheck", value.ToLocalTime().ToString("g", _l.Culture))
        : _l["Update.LastCheck.Never"];

    public IReadOnlyList<SettingsOption<AppLanguage>> Languages { get; }

    public IReadOnlyList<SettingsOption<AppTheme>> Themes { get; }

    public IReadOnlyList<SettingsOption<ThresholdUnit>> ThresholdUnits { get; }

    /// <summary>FR-8: false while an operation that uses the quarantine runs; fixed when the window opens.</summary>
    public bool IsFolderEditable { get; }

    /// <summary>F-078: false when HKCU of the process is not the HKCU of the person at the computer (or that is unknown).</summary>
    public bool IsExplorerMenuAvailable { get; }

    public bool IsExplorerMenuUnavailable => !IsExplorerMenuAvailable;

    public bool IsFolderLocked => !IsFolderEditable;

    public string PreviousFoldersHint => _l.Format("Settings.Hint.PreviousFolders", _store.Current.PreviousQuarantineFolders.Count);

    /// <summary>Completes when every write asked for so far is done. Never faults.</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>Grows with every refused folder and failed write: the window comes back when this happens while it closes.</summary>
    public int FailureCount { get; private set; }

    [ObservableProperty]
    private AppLanguage _language;

    [ObservableProperty]
    private AppTheme _theme;

    [ObservableProperty]
    private bool _autoRefresh;

    [ObservableProperty]
    private bool _showSystemComponents;

    [ObservableProperty]
    private bool _showLowConfidence;

    [ObservableProperty]
    private bool _showOtherPrograms;

    [ObservableProperty]
    private bool _silentUninstall;

    [ObservableProperty]
    private bool _closeProcesses;

    [ObservableProperty]
    private bool _useFileQuarantine;

    [ObservableProperty]
    private bool _explorerMenuEnabled;

    [ObservableProperty]
    private string _retentionText;

    [ObservableProperty]
    private string _limitText;

    [ObservableProperty]
    private string _thresholdText;

    [ObservableProperty]
    private ThresholdUnit _selectedThresholdUnit;

    [ObservableProperty]
    private string _folderText;

    [ObservableProperty]
    private string? _retentionError;

    [ObservableProperty]
    private string? _limitError;

    [ObservableProperty]
    private string? _thresholdError;

    /// <summary>The folder is refused by the check (FR-5) or could not be saved; cleared when the text changes.</summary>
    [ObservableProperty]
    private string? _folderError;

    /// <summary>The message of a failed save (FR-7).</summary>
    [ObservableProperty]
    private string? _saveError;

    public bool HasFolderError => FolderError is not null;

    public bool HasSaveError => SaveError is not null;

    /// <summary>The typed folder differs from the current one (ignoring case and a trailing separator): the guard decides (FR-5).</summary>
    public bool FolderChanged => IsFolderEditable && !SettingsSaver.SameFolder(FolderText, _store.Current.QuarantineFolder);

    partial void OnLanguageChanged(AppLanguage value) => Save(nameof(Language), s => s with { Language = value });

    partial void OnThemeChanged(AppTheme value) => Save(nameof(Theme), s => s with { Theme = value });

    partial void OnAutoRefreshChanged(bool value) => Save(nameof(AutoRefresh), s => s with { AutoRefresh = value });

    partial void OnShowSystemComponentsChanged(bool value) =>
        Save(nameof(ShowSystemComponents), s => s with { ShowSystemComponents = value });

    partial void OnShowOtherProgramsChanged(bool value) => Save(nameof(ShowOtherPrograms), s => s with { ShowOtherPrograms = value });

    partial void OnShowLowConfidenceChanged(bool value) => Save(nameof(ShowLowConfidence), s => s with { ShowLowConfidence = value });

    partial void OnSilentUninstallChanged(bool value) => Save(nameof(SilentUninstall), s => s with { SilentUninstall = value });

    partial void OnCloseProcessesChanged(bool value) => Save(nameof(CloseProcesses), s => s with { CloseProcesses = value });

    partial void OnUseFileQuarantineChanged(bool value) => Save(nameof(UseFileQuarantine), s => s with { UseFileQuarantine = value });

    partial void OnExplorerMenuEnabledChanged(bool value)
    {
        if (IsExplorerMenuAvailable)
        {
            Save(nameof(ExplorerMenuEnabled), s => s with { ExplorerMenuEnabled = value });
        }
    }

    partial void OnCheckUpdatesAutomaticallyChanged(bool value) =>
        Save(nameof(CheckUpdatesAutomatically), s => s with { CheckUpdatesAutomatically = value });

    /// <summary>The input of the number fields has ended: every valid value that differs from the saved one is written.</summary>
    [RelayCommand]
    internal void CommitNumbers()
    {
        if (RetentionError is null && TryParseWhole(RetentionText, out var days))
        {
            Save(nameof(RetentionText), s => s with { QuarantineRetentionDays = (int)days });
        }

        if (LimitError is null && TryParseWhole(LimitText, out var gb))
        {
            // The same text as the saved value shows: kept as it is, even if it is not a whole number of GB.
            var text = gb.ToString(CultureInfo.InvariantCulture);
            Save(nameof(LimitText), s => LimitOf(s) == text ? s : s with { QuarantineLimitBytes = gb * OneGb });
        }

        if (ThresholdError is null && TryParseWhole(ThresholdText, out var value))
        {
            var unit = SelectedThresholdUnit;
            var typed = (value.ToString(CultureInfo.InvariantCulture), unit);
            var bytes = value * (unit == ThresholdUnit.Gb ? OneGb : OneMb);
            Save(nameof(ThresholdText), s => ThresholdOf(s) == typed ? s : s with { PermanentDeleteThresholdBytes = bytes });
        }
    }

    // The saver writes one at a time, in the order of the changes.
    private void Save(string field, Func<AppSettings, AppSettings> change)
    {
        if (_reverting)
        {
            return;
        }

        var version = _versions.GetValueOrDefault(field) + 1;
        _versions[field] = version;
        var failures = FailureCount;
        Pending = ShowResultAsync(Pending, field, version, _saver.SaveAsync(change), failures);
    }

    private async Task ShowResultAsync(Task previous, string field, int version, Task<SaveOutcome> write, int failures)
    {
        await previous.ConfigureAwait(true);
        var outcome = await write.ConfigureAwait(true);
        if (outcome.Status == SettingsSaveStatus.Unchanged)
        {
            return;
        }

        if (outcome.Status == SettingsSaveStatus.Saved)
        {
            if (failures == FailureCount)
            {
                SaveError = null; // an earlier message stays until a change made after it
            }

            return;
        }

        FailureCount++;
        SaveError = outcome.Message;
        if (_versions[field] == version)
        {
            Revert(field);
        }
    }

    // The control shows what is stored: a switch never claims a state that was not written.
    private void Revert(string field)
    {
        var current = _store.Current;
        _reverting = true;
        try
        {
            switch (field)
            {
                case nameof(Language): Language = current.Language; break;
                case nameof(Theme): Theme = current.Theme; break;
                case nameof(AutoRefresh): AutoRefresh = current.AutoRefresh; break;
                case nameof(ShowSystemComponents): ShowSystemComponents = current.ShowSystemComponents; break;
                case nameof(ShowOtherPrograms): ShowOtherPrograms = current.ShowOtherPrograms; break;
                case nameof(ShowLowConfidence): ShowLowConfidence = current.ShowLowConfidence; break;
                case nameof(SilentUninstall): SilentUninstall = current.SilentUninstall; break;
                case nameof(CloseProcesses): CloseProcesses = current.CloseProcesses; break;
                case nameof(UseFileQuarantine): UseFileQuarantine = current.UseFileQuarantine; break;
                case nameof(ExplorerMenuEnabled): ExplorerMenuEnabled = current.ExplorerMenuEnabled; break;
                case nameof(CheckUpdatesAutomatically): CheckUpdatesAutomatically = current.CheckUpdatesAutomatically; break;
                case nameof(RetentionText): RetentionText = RetentionOf(current); break;
                case nameof(LimitText): LimitText = LimitOf(current); break;
                case nameof(ThresholdText): (ThresholdText, SelectedThresholdUnit) = ThresholdOf(current); break;
                default: break;
            }
        }
        finally
        {
            _reverting = false;
        }
    }

    /// <summary>The input of the folder has ended (FR-5): an accepted new folder raises <see cref="FolderApproved"/>.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CommitFolderAsync()
    {
        if (IsFolderEditable && string.IsNullOrWhiteSpace(FolderText))
        {
            FolderError = _l["Settings.FolderReason.NotNormalizable"]; // on closing a blank field is just dropped
            return;
        }

        if (await CheckFolderAsync().ConfigureAwait(true) is { } folder)
        {
            FolderApproved?.Invoke(folder);
        }
    }

    /// <summary>The folder typed when the window closes. A refusal the person has already seen is dropped without a new check.</summary>
    internal Task<string?> CheckFolderOnCloseAsync() => FolderError is null ? CheckFolderAsync() : Task.FromResult<string?>(null);

    /// <summary>The new folder to confirm, or null: unchanged, locked or refused (then <see cref="FolderError"/> says why).</summary>
    private Task<string?> CheckFolderAsync()
    {
        if (!FolderChanged || string.IsNullOrWhiteSpace(FolderText))
        {
            return Task.FromResult<string?>(null);
        }

        var folder = FolderText.Trim();
        if (_folderCheck is { IsCompleted: false } running && _checkedFolder == folder)
        {
            return running;
        }

        _checkedFolder = folder;
        return _folderCheck = RunAsync();

        async Task<string?> RunAsync()
        {
            var check = await _checker.CheckAsync(folder).ConfigureAwait(true);
            if (folder != FolderText.Trim())
            {
                return null; // typed further meanwhile
            }

            if (check.IsAcceptable)
            {
                return folder;
            }

            FailureCount++;
            FolderError = check.Error ?? _l["Settings.Folder.CheckFailed"];
            return null;
        }
    }

    /// <summary>Saves the confirmed folder. On failure the field shows the stored folder again, with the reason.</summary>
    internal async Task<bool> ApplyFolderAsync(string folder)
    {
        await Pending.ConfigureAwait(true);
        SaveError = null;
        var outcome = await _saver.SaveAsync(s => s with { QuarantineFolder = folder }).ConfigureAwait(true);
        if (outcome.Status == SettingsSaveStatus.Saved)
        {
            FolderText = _store.Current.QuarantineFolder;
            OnPropertyChanged(nameof(PreviousFoldersHint));
            return true;
        }

        FailureCount++;
        RevertFolder(); // first: a change of the text clears FolderError
        if (outcome.Status == SettingsSaveStatus.OperationRunning)
        {
            FolderError = outcome.Message;
        }
        else
        {
            SaveError = outcome.Message;
        }

        return false;
    }

    internal void RevertFolder() => FolderText = _store.Current.QuarantineFolder;

    /// <summary>The window is gone for good.</summary>
    internal void Detach() => _l.PropertyChanged -= OnLocalizerChanged;

    [RelayCommand(CanExecute = nameof(IsFolderEditable))]
    private async Task BrowseAsync()
    {
        var picked = _picker.PickFolder(FolderText);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            FolderText = picked;
        }

        await CommitFolderAsync().ConfigureAwait(true); // also after a cancelled dialog: the typed text is still waiting
    }

    [RelayCommand(CanExecute = nameof(IsFolderEditable))]
    private async Task ResetFolderAsync()
    {
        // Computed here, not on open: opening does no I/O (FR-1).
        var root = _environment.GetKnownFolder(KnownFolder.SystemDrive) ?? @"C:\";
        FolderText = Path.Combine(root, AppSettings.DefaultQuarantineFolderName);
        await CommitFolderAsync().ConfigureAwait(true);
    }

    // The open window stays after a change of the language: the texts made in code follow it.
    private void OnLocalizerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        foreach (var option in Languages)
        {
            option.Label = _l.FormatEnum(option.Value);
        }

        foreach (var option in Themes)
        {
            option.Label = _l.FormatEnum(option.Value);
        }

        foreach (var option in ThresholdUnits)
        {
            option.Label = _l[option.Value == ThresholdUnit.Mb ? "Settings.Unit.Mb" : "Settings.Unit.Gb"];
        }

        Revalidate();
        FolderError = null; // captured text of the old language
        SaveError = null;
        UpdateCheckResult = null;
        LastUpdateCheckText = FormatLastCheck(_store.Current.LastUpdateCheckUtc);
        OnPropertyChanged(nameof(PreviousFoldersHint));
        OnPropertyChanged(nameof(VersionText));
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(FolderError))
        {
            OnPropertyChanged(nameof(HasFolderError));
        }
        else if (e.PropertyName is nameof(SaveError))
        {
            OnPropertyChanged(nameof(HasSaveError));
        }
        else if (e.PropertyName is not null && InputProperties.Contains(e.PropertyName))
        {
            if (e.PropertyName == nameof(FolderText))
            {
                FolderError = null;
            }

            Revalidate();

            // The unit is a list: saved as soon as the pair is valid.
            if (e.PropertyName == nameof(SelectedThresholdUnit) && !_reverting)
            {
                CommitNumbers();
            }
        }
    }

    private void Revalidate()
    {
        RetentionError = TryParseWhole(RetentionText, out var days) && days is >= AppSettings.MinRetentionDays and <= AppSettings.MaxRetentionDays
            ? null
            : _l.Format("Settings.Error.Range", AppSettings.MinRetentionDays, AppSettings.MaxRetentionDays);
        var minGb = AppSettings.MinQuarantineLimitBytes / OneGb;
        var maxGb = AppSettings.MaxQuarantineLimitBytes / OneGb;
        LimitError = TryParseWhole(LimitText, out var gb) && gb >= minGb && gb <= maxGb ? null : _l.Format("Settings.Error.Range", minGb, maxGb);
        var (minUnit, maxUnit) = ThresholdRange(SelectedThresholdUnit);
        ThresholdError = TryParseWhole(ThresholdText, out var value) && value >= minUnit && value <= maxUnit
            ? null
            : _l.Format("Settings.Error.Range", minUnit, maxUnit);
    }

    private static string RetentionOf(AppSettings settings) => settings.QuarantineRetentionDays.ToString(CultureInfo.InvariantCulture);

    private static string LimitOf(AppSettings settings) => (settings.QuarantineLimitBytes / OneGb).ToString(CultureInfo.InvariantCulture);

    private static (string Text, ThresholdUnit Unit) ThresholdOf(AppSettings settings)
    {
        var wholeGb = settings.PermanentDeleteThresholdBytes % OneGb == 0;
        var number = settings.PermanentDeleteThresholdBytes / (wholeGb ? OneGb : OneMb);
        return (number.ToString(CultureInfo.InvariantCulture), wholeGb ? ThresholdUnit.Gb : ThresholdUnit.Mb);
    }

    private static (long Min, long Max) ThresholdRange(ThresholdUnit unit) => unit == ThresholdUnit.Gb
        ? (AppSettings.MinPermanentDeleteThresholdBytes / OneGb + (AppSettings.MinPermanentDeleteThresholdBytes % OneGb == 0 ? 0 : 1) , AppSettings.MaxPermanentDeleteThresholdBytes / OneGb)
        : (AppSettings.MinPermanentDeleteThresholdBytes / OneMb, AppSettings.MaxPermanentDeleteThresholdBytes / OneMb);

    private static bool TryParseWhole(string? text, out long value) =>
        long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
