using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Platform.Instance;

namespace Uninstaller.App.Shell;

public sealed class ShellDialogs(IDialogService dialogs, ILocalizer l)
{
    public Task WarnAsync(SessionAccountMatch match) =>
        match == SessionAccountMatch.Same
            ? Task.CompletedTask
            : dialogs.ShowAsync(new MessageDialogViewModel(l, DialogSeverity.Warning, l["Startup.Visibility"],
                l[match == SessionAccountMatch.Different ? "Startup.OtherAdministrator" : "Startup.UnknownAccount"],
                buttonLabel: l["Startup.Understood"]));
}
