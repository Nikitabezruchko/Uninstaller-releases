using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>F-058 FR-3: a pluggable warning of the confirmation dialog (running processes, restore point…).</summary>
public interface IUninstallWarningProvider
{
    /// <summary>The localized text, or null when there is nothing to warn about. Reads only.</summary>
    Task<string?> GetWarningAsync(InstalledProgram program, CancellationToken ct);
}

/// <summary>A warning block of the dialog; <paramref name="IsError"/> — the removal is impossible.</summary>
public sealed record UninstallWarning(string Text, bool IsError = false);

/// <summary>The content of the dialog between the title and the buttons.</summary>
public sealed partial class UninstallConfirmBody : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCommand))]
    private string? _commandText;

    [ObservableProperty]
    private string? _commandFull;

    [ObservableProperty]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    private IReadOnlyList<UninstallWarning> _warnings = [];

    public UninstallConfirmBody(ProgramCard card, IReadOnlyList<string> actions)
    {
        Card = card;
        SetActions(actions);
    }

    internal void SetActions(IReadOnlyList<string> actions) => Actions = [.. actions.Select((text, i) => $"{i + 1}. {text}")];

    public ProgramCard Card { get; }

    /// <summary>"What will happen".</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _actions = [];

    public bool HasCommand => CommandText is not null;

    public bool HasWarnings => Warnings.Count > 0;

    internal void SetCommand(ILocalizer l, string executable, bool package)
    {
        CommandFull = executable;
        CommandText = l.Format(package ? "Confirm.WillRemovePackage" : "Confirm.WillRun", executable);
    }
}

/// <summary>
/// F-058: the only way into the removal. The result is <see cref="DialogAck"/> for "Remove" and null for every way out. The start
/// focus and Enter are on "Cancel"; "Remove" is off until the check of the uninstaller has answered. A program whose uninstaller is
/// missing (or did not start last time) is removed without it (F-057): the dialog says so, the button is the same.
/// </summary>
public sealed class UninstallConfirmViewModel : DialogViewModel<DialogAck>
{
    private readonly InstalledProgram _program;
    private readonly Func<CancellationToken, Task<ForcedAssessment>>? _withoutUninstaller;
    private readonly bool _startFailedBefore;
    private readonly bool _useFileQuarantine;
    private readonly IUninstallerCheck _check;
    private readonly IReadOnlyList<IUninstallWarningProvider> _providers;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly RelayCommand _remove;
    private bool _allowed;

    public UninstallConfirmViewModel(
        InstalledProgram program, IUninstallerCheck check, IEnumerable<IUninstallWarningProvider> providers,
        IUiDispatcher ui, ILocalizer l, ILogger log,
        Func<CancellationToken, Task<ForcedAssessment>>? withoutUninstaller = null, bool startFailedBefore = false,
        bool useFileQuarantine = true)
        : base(Format(l, program), null, null, null, log)
    {
        _program = program;
        _withoutUninstaller = withoutUninstaller;
        _startFailedBefore = startFailedBefore;
        _useFileQuarantine = useFileQuarantine;
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _providers = [.. providers];
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l;
        _log = log;

        Content = new UninstallConfirmBody(
            new ProgramCard(program, l), [l["Confirm.Action.Uninstaller"], l["Confirm.Action.Scan"], l["Confirm.Action.Choose"]]) { IsChecking = true };
        Body = Content;

        _remove = new RelayCommand(
            () =>
            {
                if (_allowed) // Execute does not ask CanExecute by itself
                {
                    Complete(DialogAck.Instance);
                }
            },
            () => _allowed);
        var cancel = CreateButton(l["Dialog.Cancel"], Cancel, isCancel: true);
        SetButtons(cancel, new DialogButtonViewModel(l["Confirm.Remove"], IsPrimary: true, IsDanger: false, IsCancel: false, _remove));

        SetDefaultButton(cancel);
        Completed += () => _cts.Cancel();
    }

    public UninstallConfirmBody Content { get; }

    /// <summary>F-057: the confirmed removal goes on without the program's own uninstaller.</summary>
    public bool WithoutUninstaller { get; private set; }

    /// <summary>The warnings and the check of the uninstaller; the dialog is shown without waiting for it (NFR-1).</summary>
    public async Task CheckAsync()
    {
        var ct = _cts.Token;
        var warnings = new List<UninstallWarning>();
        if ((_program.Traits & ProgramTraits.NoLeftoverSearch) != 0)
        {
            warnings.Add(new(_l["Confirm.Warning.System"]));
        }

        UninstallerCheck? check = null;
        var withoutUninstaller = false;
        try
        {
            foreach (var provider in _providers)
            {
                try
                {
                    if (await Task.Run(() => provider.GetWarningAsync(_program, ct), ct).ConfigureAwait(false) is { } text)
                    {
                        warnings.Add(new(text));
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested) // F-060 FR-6: a timeout (cancellation not from the dialog) is the failure of this check
                {
                    _log.LogError(e, "A warning of the confirmation dialog failed for {Program}.", _program.Id);
                }
            }

            var reason = "CheckError";
            if (!_startFailedBefore)
            {
                try
                {
                    check = await Task.Run(() => _check.CheckAsync(_program, ct), ct).ConfigureAwait(false);
                    reason = check.Reason?.ToString() ?? reason;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log.LogError(e, "The uninstaller check of {Program} failed.", _program.Id);
                }
            }

            if (check is not { Found: true })
            {
                var assessment = await AssessAsync(ct).ConfigureAwait(false);
                withoutUninstaller = assessment is { Refusal: null } && (_startFailedBefore || !assessment.NativeAvailable);
                if (withoutUninstaller)
                {
                    warnings.Insert(0, new(_startFailedBefore ? _l["Confirm.Warning.StartFailed"]
                        : _l.Format("Confirm.Warning.Forced", _l["Uninstall.Reason." + reason])));
                }
                else
                {
                    if (assessment?.Refusal is { } refusal
                        && _program.Data.InstallerType is not (InstallerType.Store or InstallerType.Scoop or InstallerType.Chocolatey))
                    {
                        warnings.Insert(0, new(_l["Force.Refused." + refusal], IsError: true));
                    }

                    warnings.Insert(0, NotFound(reason));
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return; // the dialog is closed
        }

        // F-057 FR-6 (P-109): said before the press - a refusing uninstaller is followed by a removal without a second question.
        if (check is { Found: true } && !withoutUninstaller && UninstallRefusal.Covers(_program))
        {
            warnings.Add(new(_l[_useFileQuarantine ? "Confirm.Warning.Refusal" : "Confirm.Warning.RefusalPermanent"]));
        }

        _ui.Post(() =>
        {
            if (ct.IsCancellationRequested)
            {
                return; // FR-6: a closed dialog is not updated
            }

            Content.Warnings = warnings;
            Content.IsChecking = false;
            if (check is { Executable: { } executable })
            {
                Content.SetCommand(_l, executable, _program.Data.InstallerType == InstallerType.Store);
            }

            if (withoutUninstaller)
            {
                Content.SetActions([_l["Confirm.Action.Scan"], _l["Confirm.Action.Choose"]]);
            }

            WithoutUninstaller = withoutUninstaller;
            _allowed = withoutUninstaller || check is { Found: true };
            _remove.NotifyCanExecuteChanged();
        });
    }

    /// <summary>F-057 FR-2: may the program be removed without its uninstaller; null — unknown, that is no (fail-closed).</summary>
    private async Task<ForcedAssessment?> AssessAsync(CancellationToken ct)
    {
        if (_withoutUninstaller is not { } assess)
        {
            return null;
        }

        try
        {
            return await Task.Run(() => assess(ct), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _log.LogError(e, "Checking whether {Program} can be removed without its uninstaller failed.", _program.Id);
            return null;
        }
    }

    private static string Format(ILocalizer l, InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(program);
        return l.Format("Confirm.Title", program.DisplayName);
    }

    private UninstallWarning NotFound(string reason) =>
        new(_l.Format(_program.Data.InstallerType == InstallerType.Store ? "Confirm.Warning.StoreRefused" : "Confirm.Warning.NotFound",
            _l[$"Uninstall.Reason.{reason}"]), IsError: true);
}
