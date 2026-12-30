using System.Runtime.InteropServices;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Localization;
using Uninstaller.App.Shell;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>Shared commands for the path of a file system finding. Neither changes the removal selection.</summary>
public sealed partial class ResultPathActions
{
    private readonly IShellLauncher _shell;
    private readonly UiNotices _notices;
    private readonly ILocalizer _localizer;
    private readonly Action<string> _copy;

    public ResultPathActions(IShellLauncher shell, UiNotices notices, ILocalizer localizer)
        : this(shell, notices, localizer, Clipboard.SetText)
    {
    }

    internal ResultPathActions(IShellLauncher shell, UiNotices notices, ILocalizer localizer, Action<string> copy)
    {
        _shell = shell;
        _notices = notices;
        _localizer = localizer;
        _copy = copy;
    }

    [RelayCommand(CanExecute = nameof(HasPath))]
    private async Task OpenLocationAsync(FileSystemTarget? target)
    {
        if (target is null)
        {
            return;
        }

        try
        {
            await _shell.OpenLocationAsync(target.Path.Value, target.IsDirectory);
        }
        catch (SystemIoException e)
        {
            _notices.Show(_localizer[e.Kind == IoErrorKind.NotFound ? "Results.LocationMissing" : "Results.LocationFailed"]);
        }
    }

    [RelayCommand(CanExecute = nameof(HasPath))]
    private void CopyPath(FileSystemTarget? target)
    {
        if (target is null)
        {
            return;
        }

        try
        {
            _copy(target.Path.Value);
        }
        catch (ExternalException)
        {
            _notices.Show(_localizer["Results.CopyPathFailed"]);
        }
    }

    private static bool HasPath(FileSystemTarget? target) => target is not null;
}
