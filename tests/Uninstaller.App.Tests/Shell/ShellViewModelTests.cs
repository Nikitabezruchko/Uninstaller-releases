using Uninstaller.App.Dialogs;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Shell;

/// <summary>F-013 AC-5, AC-6.</summary>
public sealed class ShellViewModelTests
{
    private sealed class Screen : ScreenViewModel;

    [Fact]
    public void Created_ShowsEmptyPlaceholder_AndEmptyPanels_AC5()
    {
        var shell = new ShellViewModel(new NavigationService(), new ImmediateDispatcher(), new DialogHostViewModel());

        Assert.IsType<EmptyScreenViewModel>(shell.CurrentScreen);
        Assert.Null(shell.SidebarContent);
        Assert.Null(shell.InspectorContent);
    }

    [Fact]
    public void Placeholder_IsReplacedWithoutHistory_SoBackDoesNotReturnToIt()
    {
        var navigation = new NavigationService();
        _ = new ShellViewModel(navigation, new ImmediateDispatcher(), new DialogHostViewModel());

        navigation.NavigateTo(new Screen(), addToHistory: false);

        Assert.False(navigation.CanGoBack);
    }

    [Fact]
    public void NavigationFromBackgroundThread_ChangesCurrentScreenOnlyOnTheUiThread_AC6()
    {
        var navigation = new NavigationService();
        var ui = new ManualDispatcher();
        var shell = new ShellViewModel(navigation, ui, new DialogHostViewModel());
        var placeholder = shell.CurrentScreen;
        var changedOnThread = new List<int>();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.CurrentScreen))
            {
                changedOnThread.Add(Environment.CurrentManagedThreadId);
            }
        };
        Screen target = new();

        var background = new Thread(() => navigation.NavigateTo(target));
        background.Start();
        background.Join();

        Assert.Same(placeholder, shell.CurrentScreen); // nothing happens until the UI thread runs its queue
        ui.RunAll();
        Assert.Same(target, shell.CurrentScreen);
        Assert.Equal([ui.UiThreadId], changedOnThread);
    }
}
