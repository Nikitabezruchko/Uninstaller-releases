using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Reports;

namespace Uninstaller.App.Screens.Report;

public sealed record ReportScreenshot(ReportImage Image, string Label);

/// <summary>
/// F-094: the report window. What was typed and attached lives as long as the application, until the report is sent.
/// Nothing leaves the computer except by <see cref="SendCommand"/>; <see cref="SaveCommand"/> writes the same ZIP to the desktop.
/// </summary>
public sealed partial class ReportFormViewModel : ObservableObject
{
    private readonly ReportSender _sender;
    private readonly IReportFiles _files;
    private readonly IReportPicker _picker;
    private readonly ISystemEnvironment _environment;
    private readonly Func<PersonalDataMasker> _masker;
    private readonly ILocalizer _l;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private string _details = string.Empty;
    private Task<IReadOnlyList<ReportLog>> _logs = Task.FromResult<IReadOnlyList<ReportLog>>([]);
    private IReadOnlyList<ReportLog>? _collected;
    private CancellationTokenSource? _sending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(SaveCommand))]
    private string _description = string.Empty;

    [ObservableProperty]
    private bool _attachLogs = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(SaveCommand), nameof(AddFilesCommand), nameof(PasteCommand), nameof(RemoveCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool _isSent;

    [ObservableProperty]
    private string? _status;

    public ReportFormViewModel(
        ReportSender sender, IReportFiles files, IReportPicker picker, ISystemEnvironment environment, Func<PersonalDataMasker> masker,
        ILocalizer l, TimeProvider time, ILogger log)
    {
        _sender = sender;
        _files = files;
        _picker = picker;
        _environment = environment;
        _masker = masker;
        _l = l;
        _time = time;
        _log = log;
        Screenshots.CollectionChanged += (_, _) =>
        {
            RefreshAttachments();
            AddFilesCommand.NotifyCanExecuteChanged();
            PasteCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>Set by the window that shows the form.</summary>
    internal Action? CloseRequested { get; set; }

    public bool CanSendAtAll => _sender.IsAvailable;

    public ObservableCollection<ReportScreenshot> Screenshots { get; } = [];

    /// <summary>The files of the ZIP, for the expandable list.</summary>
    public ObservableCollection<string> Attachments { get; } = [];

    /// <summary>A new opening of the window: the facts of this moment; the typed text stays unless it was already sent.</summary>
    internal void Begin(string details, Task<IReadOnlyList<ReportLog>> logs)
    {
        if (IsSent)
        {
            Description = string.Empty;
            Screenshots.Clear();
            IsSent = false;
        }

        _details = details;
        _collected = null;
        _logs = logs;
        Status = CanSendAtAll ? null : _l["Report.Unavailable"];
        RefreshAttachments();
        _ = WaitForLogsAsync(logs);
    }

    private async Task WaitForLogsAsync(Task<IReadOnlyList<ReportLog>> logs)
    {
        try
        {
            var collected = await logs;
            if (ReferenceEquals(logs, _logs))
            {
                _collected = collected;
                RefreshAttachments();
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "The logs of the report were not collected.");
        }
    }

    partial void OnAttachLogsChanged(bool value) => RefreshAttachments();

    private void RefreshAttachments()
    {
        Attachments.Clear();
        Attachments.Add("description.txt");
        Attachments.Add("report.txt");
        if (AttachLogs)
        {
            foreach (var log in _collected ?? [])
            {
                Attachments.Add(log.Name);
            }
        }

        for (var i = 0; i < Screenshots.Count; i++)
        {
            Attachments.Add(string.Create(CultureInfo.InvariantCulture, $"screenshot-{i + 1}.{Screenshots[i].Image.Extension}"));
        }
    }

    private bool CanAdd() => !IsBusy && Screenshots.Count < ReportPackager.MaxImages;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddFilesAsync()
    {
        try
        {
            foreach (var path in _picker.PickImages())
            {
                if (Screenshots.Count >= ReportPackager.MaxImages)
                {
                    Status = _l.Format("Report.ImageLimit", ReportPackager.MaxImages);
                    break;
                }

                Add(await Task.Run(() => _files.Read(path, ScreenshotEncoder.MaxSourceBytes) is { } bytes ? ScreenshotEncoder.Prepare(bytes) : null));
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "A screenshot was not attached.");
            Status = _l["Report.ImageFailed"];
        }
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task PasteAsync()
    {
        try
        {
            if (_picker.ReadClipboardImage() is { } picture)
            {
                Add(await Task.Run(() => ScreenshotEncoder.Prepare(ScreenshotEncoder.Encode(new PngBitmapEncoder(), picture))));
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "A screenshot was not pasted.");
            Status = _l["Report.ImageFailed"];
        }
    }

    private void Add(ReportImage? image)
    {
        if (image is null)
        {
            Status = _l["Report.ImageFailed"];
        }
        else if (Screenshots.Count < ReportPackager.MaxImages)
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"{_l["Report.Screenshot"]} {Screenshots.Count + 1} ({_l.FormatSize(image.Data.Length)})");
            Screenshots.Add(new ReportScreenshot(image, label));
        }
    }

    private bool CanRemove(ReportScreenshot? item) => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove(ReportScreenshot? item)
    {
        if (item is not null)
        {
            Screenshots.Remove(item);
        }
    }

    private bool HasText() => !string.IsNullOrWhiteSpace(Description) && !IsBusy;

    private bool CanSend() => HasText() && !IsSent && CanSendAtAll;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        if (!CanSend())
        {
            return;
        }

        using var cancel = new CancellationTokenSource();
        _sending = cancel;
        IsBusy = true;
        Status = _l["Report.Sending"];
        try
        {
            var (package, description) = await BuildAsync(cancel.Token);
            var result = await Task.Run(() => _sender.SendAsync(package, description, cancel.Token), cancel.Token);
            if (result.Status == SendStatus.Sent)
            {
                IsSent = true;
                Status = _l.Format("Report.Sent", result.Number!);
            }
            else
            {
                Status = _l[$"Report.Error.{result.Status}"];
            }
        }
        catch (OperationCanceledException)
        {
            Status = _l["Report.Cancelled"];
        }
        catch (Exception e)
        {
            _log.LogError(e, "Sending the report failed.");
            Status = _l["Report.Error.Refused"];
        }
        finally
        {
            _sending = null;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasText))]
    private async Task SaveAsync()
    {
        if (!HasText())
        {
            return;
        }

        IsBusy = true;
        try
        {
            var (package, _) = await BuildAsync(CancellationToken.None);
            var name = "Uninstaller-report-" + _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var path = await Task.Run(() => _files.SaveNew(
                _environment.GetKnownFolder(KnownFolder.Desktop) ?? throw new SystemIoException(IoErrorKind.NotFound, "Desktop"),
                name, package.Zip));
            Status = _l.Format("Report.Saved", path);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Saving the report failed.");
            Status = _l["Report.SaveFailed"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>"Cancel": stops the sending; otherwise closes the window. Nothing typed is lost either way.</summary>
    [RelayCommand]
    private void Cancel()
    {
        if (_sending is not null)
        {
            CancelSending();
        }
        else
        {
            CloseRequested?.Invoke();
        }
    }

    internal void CancelSending() => _sending?.Cancel();

    private async Task<(ReportPackage Package, string Description)> BuildAsync(CancellationToken ct)
    {
        IReadOnlyList<ReportLog> logs = [];
        if (AttachLogs)
        {
            try
            {
                logs = await _logs.WaitAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logs = [new ReportLog("logs/not-collected.txt", [$"{e.GetType().Name}: {e.Message}"])];
            }
        }

        var description = Description.Length <= ReportPackager.MaxDescriptionLength
            ? Description : Description[..ReportPackager.MaxDescriptionLength];
        var content = new ReportContent(description, _details, logs, [.. Screenshots.Select(s => s.Image)]);
        return await Task.Run(
            () =>
            {
                var masker = _masker();
                return (ReportPackager.Build(content, masker, ct), masker.Mask(description));
            },
            ct);
    }
}
