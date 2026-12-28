using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.Core.Reports;

namespace Uninstaller.App.Screens.Report;

/// <summary>The report window: a dialog with its own buttons inside the body.</summary>
public sealed class ReportDialogViewModel : DialogViewModel<DialogAck>
{
    public ReportDialogViewModel(ReportFormViewModel form, ILocalizer l)
        : base(Text(l), null, null, null, null)
    {
        Body = Form = form ?? throw new ArgumentNullException(nameof(form));
        form.CloseRequested = Cancel;
    }

    public ReportFormViewModel Form { get; }

    protected override void SetCancelledResult()
    {
        Form.CancelSending();
        base.SetCancelledResult();
    }

    private static string Text(ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        return l["Report.Title"];
    }
}

/// <summary>
/// F-094 FR-1: "Something wrong?". It has its own dialog layer above the one of the application: a question of a running
/// scenario stays open underneath, unanswered, and nothing is paused.
/// </summary>
public sealed partial class ReportService : ObservableObject
{
    private readonly ReportContext _context;
    private readonly ReportCollector _collector;
    private readonly ILocalizer _l;
    private readonly DialogService _dialogs;
    private readonly ILogger<ReportService> _log;

    [ObservableProperty]
    private bool _isOpen;

    public ReportService(
        ReportContext context, ReportCollector collector, ReportFormViewModel form, ILocalizer l, IUiDispatcher ui,
        ILogger<ReportService> log, ILogger<DialogService> dialogLog)
    {
        _context = context;
        _collector = collector;
        Form = form;
        _l = l;
        _log = log;
        _dialogs = new DialogService(Host, ui, dialogLog);
    }

    public DialogHostViewModel Host { get; } = new();

    public ReportFormViewModel Form { get; }

    /// <summary>UI thread. The facts are taken now, not when the report is sent.</summary>
    [RelayCommand]
    private async Task OpenAsync()
    {
        if (IsOpen)
        {
            return;
        }

        try
        {
            var details = _context.Describe();
            Form.Begin(details, _collector.CollectAsync(CancellationToken.None));
            IsOpen = true;
            await _dialogs.ShowAsync(new ReportDialogViewModel(Form, _l));
        }
        catch (Exception e)
        {
            _log.LogError(e, "The report window failed.");
        }
        finally
        {
            IsOpen = false;
        }
    }

    /// <summary>The application window is closing: its own questions must be visible.</summary>
    public void Close()
    {
        _dialogs.CancelAll();
        IsOpen = false;
    }
}
