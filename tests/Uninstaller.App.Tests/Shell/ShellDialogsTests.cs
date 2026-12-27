using System.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Dialogs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Platform.Instance;

namespace Uninstaller.App.Tests.Shell;

public sealed class ShellDialogsTests
{
    private readonly FakeDialogHost _host = new();
    private readonly LocalizationService _l = new(
        new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), NullLogger.Instance);

    private ShellDialogs Create() => new(
        new DialogService(_host, new ImmediateDispatcher(), NullLogger<DialogService>.Instance), _l);

    [Fact]
    public async Task SameAccount_DoesNotWarn()
    {
        await Create().WarnAsync(SessionAccountMatch.Same);
        Assert.Empty(_host.Presented);
    }

    [Theory]
    [InlineData(SessionAccountMatch.Different, "Startup.OtherAdministrator")]
    [InlineData(SessionAccountMatch.Unknown, "Startup.UnknownAccount")]
    public async Task Warning_WaitsForAcknowledgement(SessionAccountMatch match, string key)
    {
        var pending = Create().WarnAsync(match);
        Assert.False(pending.IsCompleted);
        var dialog = Assert.Single(_host.Presented);
        Assert.Equal(_l[key], dialog.Message);
        var button = Assert.Single(dialog.Buttons);
        Assert.Equal(_l["Startup.Understood"], button.Label);
        button.Command.Execute(null);
        await pending;
        Assert.Null(_host.Current);
    }
}
