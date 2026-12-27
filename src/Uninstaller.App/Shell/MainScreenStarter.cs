using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Services;

namespace Uninstaller.App.Shell;

/// <summary>F-022 FR-12: shows the programs list (with the category menu on the left and the inspector on the right) and starts loading
/// the catalog once the window is rendered (the first frame is not delayed by it). F-043: the "Quarantine" item goes to the bottom of the
/// side panel.</summary>
public sealed class MainScreenStarter(
    INavigationService navigation,
    ProgramsScreenViewModel screen,
    ShellViewModel shell,
    ProgramCategoriesViewModel categories,
    InspectorViewModel inspector,
    QuarantineNavViewModel? quarantine = null)
{
    private int _started;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the programs screen has been started (F-078: after the F-089 warning).</summary>
    public Task Started => _ready.Task;

    /// <summary>Only the first call does anything.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        shell.SidebarContent = categories;
        shell.SidebarFooter = quarantine;
        shell.InspectorContent = inspector;
        navigation.NavigateTo(screen, addToHistory: false); // "back" never returns to the start placeholder
        screen.Start();
        quarantine?.Start();
        _ready.TrySetResult();
    }
}
