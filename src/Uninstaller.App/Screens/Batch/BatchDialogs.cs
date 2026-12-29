using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Batch;

/// <summary>A line of the confirmation list: the program with its F-058 warnings (running processes, a launcher with games, no uninstaller…).</summary>
public sealed partial class BatchConfirmItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    private IReadOnlyList<UninstallWarning> _warnings = [];

    public BatchConfirmItem(int number, InstalledProgram program, ILocalizer l, bool showDrive = false)
    {
        Program = program;
        Number = number;
        Name = program.DisplayName;
        Row = new ProgramRowViewModel(program, l);
        Row.ShowDrive(showDrive);

        // The dialog keeps one snapshot: a size still being measured would stay "…" forever, so only a known one is shown.
        SizeText = program.Data.SizeState == SizeState.Calculating || Row.SizeText == RowFormatter.Unknown ? "" : Row.SizeText;
    }

    public InstalledProgram Program { get; }

    /// <summary>The tile of the main list (letter, color, icon) for the same program.</summary>
    public ProgramRowViewModel Row { get; }

    /// <summary>Empty when the size is unknown.</summary>
    public string SizeText { get; }

    public int Number { get; }

    public string Name { get; }

    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>The content of the batch confirmation dialog.</summary>
public sealed partial class BatchConfirmBody : ObservableObject
{
    [ObservableProperty]
    private bool _isChecking = true;

    public BatchConfirmBody(string intro, IReadOnlyList<BatchConfirmItem> items)
    {
        Intro = intro;
        Items = items;
    }

    public string Intro { get; }

    public IReadOnlyList<BatchConfirmItem> Items { get; }
}

/// <summary>
/// F-076 FR-3: one confirmation for the whole batch (the style of F-058). The result is <see cref="DialogAck"/> for "Remove N programs" and
/// null for every other way out (Cancel, Esc, the cross, closing the window). The start focus and Enter are on "Cancel".
/// </summary>
public sealed class BatchConfirmViewModel : DialogViewModel<DialogAck>
{
    private readonly IReadOnlyList<IUninstallWarningProvider> _providers;
    private readonly IUninstallerCheck _check;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();

    public BatchConfirmViewModel(IReadOnlyList<InstalledProgram> queue, IUninstallerCheck check, IEnumerable<IUninstallWarningProvider> providers,
        IUiDispatcher ui, ILocalizer l, ILogger log, bool showDrives = false)
        : base(l.Format("Batch.Confirm.Title", queue.Count), null, null, null, log)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _providers = [.. providers];
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l;
        _log = log;
        Content = new BatchConfirmBody(l["Batch.Confirm.Intro"], [.. queue.Select((p, i) => new BatchConfirmItem(i + 1, p, l, showDrives))]);
        Body = Content;
        var cancel = CreateButton(l["Dialog.Cancel"], Cancel, isCancel: true);
        SetButtons(cancel, CreateButton(l.Format("Batch.Confirm.Remove", queue.Count), () => Complete(DialogAck.Instance), isPrimary: true));
        SetDefaultButton(cancel);
        Completed += () => _cts.Cancel();
    }

    public BatchConfirmBody Content { get; }

    /// <summary>The warnings of every program; the dialog is shown without waiting for them. Reads only.</summary>
    public async Task CheckAsync()
    {
        var ct = _cts.Token;
        try
        {
            foreach (var item in Content.Items)
            {
                var warnings = new List<UninstallWarning>();
                if ((item.Program.Traits & ProgramTraits.NoLeftoverSearch) != 0)
                {
                    warnings.Add(new(_l["Confirm.Warning.System"]));
                }

                foreach (var provider in _providers)
                {
                    try
                    {
                        if (await Task.Run(() => provider.GetWarningAsync(item.Program, ct), ct).ConfigureAwait(false) is { } text)
                        {
                            warnings.Add(new(text));
                        }
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        _log.LogError(e, "A warning of the batch dialog failed for {Program}.", item.Program.Id);
                    }
                }

                try
                {
                    var check = await Task.Run(() => _check.CheckAsync(item.Program, ct), ct).ConfigureAwait(false);
                    if (!check.Found)
                    {
                        // Not a blocker (FR-8): this program is skipped without a question when its turn comes.
                        warnings.Insert(0, new(_l["Batch.Confirm.NoUninstaller"], IsError: true));
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogError(e, "The uninstaller check of {Program} failed.", item.Program.Id);
                }

                var captured = item;
                _ui.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        captured.Warnings = warnings;
                    }
                });
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return; // the dialog is closed
        }

        _ui.Post(() => Content.IsChecking = false);
    }
}

/// <summary>
/// F-076 FR-8: a program failed — go on with the next one or stop the batch? The start focus and Enter are on "Stop the batch";
/// every way out except the explicit "Continue" is the conservative answer.
/// </summary>
public sealed class BatchContinueViewModel : DialogViewModel<DialogAck>
{
    public BatchContinueViewModel(string programName, string statusText, ILocalizer l, ILogger log)
        : base(l["Batch.Continue.Title"], l.Format("Batch.Continue.Message", programName, statusText), DialogSeverity.Warning, null, log)
    {
        var stop = CreateButton(l["Batch.Stop"], Cancel, isCancel: true);
        SetButtons(stop, CreateButton(l["Batch.Continue.Next"], () => Complete(DialogAck.Instance), isPrimary: true));
        SetDefaultButton(stop);
    }
}
