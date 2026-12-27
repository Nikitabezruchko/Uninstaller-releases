using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.WindowsComponents;

namespace Uninstaller.App.Screens.Extras;

/// <summary>The explanations beside the screen.</summary>
public sealed class ExtrasInspectorViewModel;

public sealed record ComponentRow(WindowsComponent Component, string StateText, string ActionText);

public sealed record LostProgramRow(LostProgram Program, string DetailsText);

/// <summary>Starts the search of the traces of a lost program. Implemented by the uninstall coordinator.</summary>
public interface ILostProgramRemoval
{
    Task ExecuteLostAsync(LostProgram lost);
}

/// <summary>F-092, F-093: optional parts of Windows and folders of programs Windows has no entry of. Neither is in the list of programs. The
/// screen only shows and asks; the rules are in Core. UI thread only.</summary>
public sealed partial class ExtrasScreenViewModel : ScreenViewModel, IRefreshableScreen, IDisposable
{
    private readonly WindowsComponentSwitch _components;
    private readonly LostProgramFinder _finder;
    private readonly ILostProgramRemoval _removal;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _l;
    private readonly UiNotices _notices;
    private readonly ILogger<ExtrasScreenViewModel> _log;
    private IReadOnlyList<WindowsComponent> _foundComponents = [];
    private IReadOnlyList<LostProgram> _foundLost = [];

    public ExtrasScreenViewModel(WindowsComponentSwitch components, LostProgramFinder finder, ILostProgramRemoval removal, IDialogService dialogs,
        ILocalizer l, UiNotices notices, ILogger<ExtrasScreenViewModel> log)
    {
        (_components, _finder, _removal, _dialogs, _l, _notices, _log) = (components, finder, removal, dialogs, l, notices, log);
        _l.PropertyChanged += OnLocalizerChanged;
    }

    [ObservableProperty]
    private IReadOnlyList<ComponentRow> _componentRows = [];

    [ObservableProperty]
    private IReadOnlyList<LostProgramRow> _lostRows = [];

    /// <summary>What is going on or why the list is empty; null — the list speaks for itself.</summary>
    [ObservableProperty]
    private string? _componentsText;

    [ObservableProperty]
    private string? _lostText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SwitchCommand))]
    private bool _isComponentsBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchLostCommand), nameof(CleanCommand))]
    private bool _isLostBusy;

    public string Title => _l["Extras.Title"];

    /// <summary>The running reads; for tests.</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;

    public void Refresh() => Loading = Task.WhenAll(LoadComponentsAsync(), SearchLostAsync());

    public void Dispose() => _l.PropertyChanged -= OnLocalizerChanged;

    private async Task LoadComponentsAsync()
    {
        if (IsComponentsBusy)
        {
            return;
        }

        IsComponentsBusy = true;
        ComponentsText = _l["Extras.Loading"];
        try
        {
            await ReadComponentsAsync();
        }
        finally
        {
            IsComponentsBusy = false;
        }
    }

    private async Task ReadComponentsAsync()
    {
        try
        {
            _foundComponents = await _components.ListAsync(CancellationToken.None);
            ComponentsText = _foundComponents.Count == 0 ? _l["Extras.Components.Empty"] : null;
        }
        catch (Exception e)
        {
            _log.LogError(e, "The components of Windows cannot be read.");
            _foundComponents = [];
            ComponentsText = _l["Extras.Components.Error"];
        }

        ShowComponents();
    }

    /// <summary>What stops working is worth naming.</summary>
    private static string? WarningOf(string component) => component.ToUpperInvariant() switch
    {
        "VIRTUALMACHINEPLATFORM" or "HYPERVISORPLATFORM" or "MICROSOFT-WINDOWS-SUBSYSTEM-LINUX" => "Extras.Warning.Virtualization",
        "PRINTING-FOUNDATION-INTERNETPRINTING-CLIENT" => "Extras.Warning.InternetPrinting",
        "INTERNET-EXPLORER-OPTIONAL-AMD64" => "Extras.Warning.InternetExplorer",
        _ => null,
    };

    private bool CanSwitch(ComponentRow? row) => !IsComponentsBusy;

    [RelayCommand(CanExecute = nameof(CanSwitch))]
    private async Task SwitchAsync(ComponentRow? row)
    {
        if (row is null || IsComponentsBusy)
        {
            return;
        }

        var (component, enable) = (row.Component, !row.Component.Enabled);
        IsComponentsBusy = true;
        try
        {
            var dialog = new ConfirmDialogViewModel(_l, _l.Format(enable ? "Extras.TurnOn.Title" : "Extras.TurnOff.Title", component.Title),
                enable ? _l["Extras.TurnOn.Text"] : _l["Extras.TurnOff.Text"] + (WarningOf(component.Name) is { } warning ? " " + _l[warning] : string.Empty), _l[enable ? "Extras.TurnOn" : "Extras.TurnOff"], logger: _log);
            if (await _dialogs.ShowAsync(dialog) is null)
            {
                return;
            }

            ComponentsText = _l.Format("Extras.Working", component.Title);
            var result = await _components.SwitchAsync(component.Name, enable);
            _notices.Show(_l.Format($"Extras.Result.{result.Status}", component.Title));
            await ReadComponentsAsync();
        }
        catch (Exception e)
        {
            _log.LogError(e, "Changing the Windows component {Name} failed.", component.Name);
            _notices.Show(_l.Format("Extras.Result.Failed", component.Title));
        }
        finally
        {
            IsComponentsBusy = false;
        }
    }

    private bool CanUseLost() => !IsLostBusy;

    [RelayCommand(CanExecute = nameof(CanUseLost))]
    private async Task SearchLostAsync()
    {
        if (IsLostBusy)
        {
            return;
        }

        IsLostBusy = true;
        LostText = _l["Extras.Lost.Searching"];
        try
        {
            var found = await _finder.FindAsync(CancellationToken.None);
            _foundLost = found.Programs;
            LostText = found.SharedFoldersSkipped ? _l["Extras.Lost.OtherUsers"] : _foundLost.Count == 0 ? _l["Extras.Lost.Empty"] : null;
        }
        catch (Exception e)
        {
            // Without the full list of programs nobody can tell whose a folder is: nothing is shown.
            _log.LogError(e, "Lost programs cannot be searched.");
            _foundLost = [];
            LostText = _l["Extras.Lost.Error"];
        }
        finally
        {
            IsLostBusy = false;
        }

        ShowLost();
    }

    private bool CanClean(LostProgramRow? row) => !IsLostBusy;

    [RelayCommand(CanExecute = nameof(CanClean))]
    private async Task CleanAsync(LostProgramRow? row)
    {
        if (row is null || IsLostBusy)
        {
            return;
        }

        IsLostBusy = true;
        try
        {
            await _removal.ExecuteLostAsync(row.Program);
        }
        finally
        {
            IsLostBusy = false;
        }
    }

    private void ShowComponents() => ComponentRows =
    [
        .. _foundComponents.Select(c => new ComponentRow(c, _l[c.Enabled ? "Extras.State.On" : "Extras.State.Off"], _l[c.Enabled ? "Extras.TurnOff" : "Extras.TurnOn"])),
    ];

    private void ShowLost() => LostRows =
        [.. _foundLost.Select(p => new LostProgramRow(p, $"{_l.FormatSize(p.SizeBytes)} · {_l.Format("Extras.Lost.Changed", _l.FormatDate(p.ChangedUtc.LocalDateTime))}"))];

    private void OnLocalizerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            OnPropertyChanged(nameof(Title));
            ShowComponents();
            ShowLost();
        }
    }
}
