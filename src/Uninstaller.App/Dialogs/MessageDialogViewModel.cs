using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;

namespace Uninstaller.App.Dialogs;

/// <summary>Icon, title, text and one "OK" button (default).</summary>
public sealed class MessageDialogViewModel : DialogViewModel<DialogAck>
{
    public MessageDialogViewModel(ILocalizer localizer, DialogSeverity severity, string title, string message,
        ILogger? logger = null, string? buttonLabel = null)
        : base(title, message, severity, null, logger)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        SetButtons(CreateButton(buttonLabel ?? localizer["Dialog.Ok"], () => Complete(DialogAck.Instance), isPrimary: true));
    }
}
