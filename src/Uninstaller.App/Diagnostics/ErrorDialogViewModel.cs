using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.App.Diagnostics;

/// <summary>The unexpected-error dialog (F-086 FR-11): short text, the logs path, "Open log folder" (stays open) and "Close".</summary>
public sealed class ErrorDialogViewModel : DialogViewModel<DialogAck>
{
    public ErrorDialogViewModel(ILocalizer localizer, string logsPath, IShellLauncher shell, ILogger? logger = null)
        : base(Required(localizer)["Error.Title"], MessageOf(localizer, logsPath), DialogSeverity.Error, null, logger)
    {
        ArgumentNullException.ThrowIfNull(shell);
        LogsPath = logsPath;
        SetButtons(
            CreateButton(localizer["Error.OpenLogs"], () => shell.OpenFolder(logsPath)),
            CreateButton(localizer["Error.Close"], () => Complete(DialogAck.Instance), isPrimary: true));
    }

    public string LogsPath { get; }

    private static ILocalizer Required(ILocalizer localizer) => localizer ?? throw new ArgumentNullException(nameof(localizer));

    private static string MessageOf(ILocalizer localizer, string logsPath) =>
        localizer["Error.Message"] + "\n\n" + localizer.Format("Error.LogsPath", logsPath);
}
