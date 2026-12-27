using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;

namespace Uninstaller.App.Dialogs;

/// <summary>Title, text, the main button and "Cancel". A dangerous main button is never the default: Enter then means "Cancel".</summary>
public sealed class ConfirmDialogViewModel : DialogViewModel<DialogAck>
{
    public ConfirmDialogViewModel(
        ILocalizer localizer, string title, string message, string confirmLabel, bool isDanger = false, DialogSeverity? severity = null, ILogger? logger = null)
        : base(title, message, severity, null, logger)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(confirmLabel);
        SetButtons(
            CreateButton(confirmLabel, () => Complete(DialogAck.Instance), isPrimary: true, isDanger: isDanger),
            CreateButton(localizer["Dialog.Cancel"], Cancel, isCancel: true));
    }
}
