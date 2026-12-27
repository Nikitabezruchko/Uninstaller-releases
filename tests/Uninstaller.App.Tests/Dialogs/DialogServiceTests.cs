using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Dialogs;

/// <summary>F-014 AC-1..AC-5, AC-9: queue, results, threads and cancellation, on a stub host and a manual "UI thread".</summary>
public sealed class DialogServiceTests
{
    private readonly FakeDialogHost _host = new();
    private readonly ManualDispatcher _ui = new();
    private readonly ListLogger<DialogService> _log = new();
    private readonly ILocalizer _l = LocalizationService.Shared;

    private DialogService Service() => new(_host, _ui, _log);

    private ConfirmDialogViewModel Confirm(string title = "T") => new(_l, title, "m", "Delete");

    private static async Task<T?> Completed<T>(Task<T?> task)
    {
        return await task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static void Press(DialogViewModel dialog, int index) => dialog.Buttons[index].Command.Execute(null);

    [Fact]
    public async Task Confirm_ReturnsAck_AndHostIsEmpty_AC1()
    {
        var service = Service();
        var dialog = Confirm();

        var task = service.ShowAsync(dialog, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted); // nothing is shown before the UI thread runs
        _ui.RunAll();
        Assert.Same(dialog, _host.Current);
        Press(dialog, 0);

        Assert.Same(DialogAck.Instance, await Completed(task)); // the answer is there at once, before the host is cleared
        _ui.RunAll();
        Assert.Null(_host.Current);
    }

    // F-081 FR-6: the update must not start under another dialog.
    [Fact]
    public async Task Update_StartsOnlyWhenItsDialogBecomesCurrent()
    {
        var service = Service();
        var first = Confirm();
        var starts = 0;
        var update = new Uninstaller.App.Updates.InstallUpdateViewModel(_l, new(2, 0, 0), _ =>
        {
            starts++;
            return Task.FromResult(Uninstaller.Core.Updates.UpdateInstallStatus.Started);
        });
        _ = service.ShowAsync(first, TestContext.Current.CancellationToken);
        var shown = service.ShowAsync(update, TestContext.Current.CancellationToken);
        _ui.RunAll();
        Assert.Equal(0, starts);

        first.Cancel();
        _ui.RunAll();

        Assert.Equal(1, starts);
        Assert.NotNull(await Completed(shown));
    }

    // An installation that fails with an exception must not leave the window covered for good.
    [Fact]
    public async Task Update_ThatThrows_StillClosesItsDialog()
    {
        var update = new Uninstaller.App.Updates.InstallUpdateViewModel(
            _l, new(2, 0, 0), _ => Task.FromException<Uninstaller.Core.Updates.UpdateInstallStatus>(new InvalidOperationException()));
        var shown = Service().ShowAsync(update, TestContext.Current.CancellationToken);
        _ui.RunAll();

        Assert.NotNull(await Completed(shown));
        Assert.True(update.Installation!.IsFaulted);
    }

    [Fact]
    public async Task Cancel_ReturnsNull_ForEveryStandardDialog_AC2()
    {
        var service = Service();
        DialogViewModel<DialogAck> message = new MessageDialogViewModel(_l, DialogSeverity.Info, "t", "m");
        DialogViewModel<DialogAck> confirm = Confirm();
        var choice = new QuarantineResultDialogViewModel("t", "m", DialogSeverity.Info, [], "Close", "Keep both", "Retry");

        var results = new List<Task>
        {
            service.ShowAsync(message, TestContext.Current.CancellationToken),
            service.ShowAsync(confirm, TestContext.Current.CancellationToken),
            service.ShowAsync(choice, TestContext.Current.CancellationToken),
        };
        foreach (var dialog in new DialogViewModel[] { message, confirm, choice })
        {
            _ui.RunAll();
            dialog.CancelCommand.Execute(null);
        }

        _ui.RunAll();
        Assert.Null(await Completed((Task<DialogAck?>)results[0]));
        Assert.Null(await Completed((Task<DialogAck?>)results[1]));
        Assert.Null(await Completed((Task<Choice<QuarantineResultAction>?>)results[2]));
    }

    [Fact]
    public async Task ThreeDialogs_AreShownOneByOneInOrder_AC3()
    {
        var service = Service();
        var (a, b, c) = (Confirm("A"), Confirm("B"), Confirm("C"));

        var tasks = new[] { service.ShowAsync(a, TestContext.Current.CancellationToken), service.ShowAsync(b, TestContext.Current.CancellationToken), service.ShowAsync(c, TestContext.Current.CancellationToken) };
        _ui.RunAll();
        Assert.Same(a, _host.Current);
        Press(a, 0);
        _ui.RunAll();
        Assert.Same(b, _host.Current);
        Press(b, 1);
        _ui.RunAll();
        Assert.Same(c, _host.Current);
        Press(c, 0);
        _ui.RunAll();

        Assert.Equal([a, b, c], _host.Presented);
        Assert.Equal(1, _host.MaxConcurrent);
        Assert.NotNull(await Completed(tasks[0]));
        Assert.Null(await Completed(tasks[1]));
        Assert.NotNull(await Completed(tasks[2]));
    }

    [Fact]
    public async Task RequestFromBackgroundThread_IsPresentedOnTheUiThread_AC4()
    {
        var service = Service();
        var dialog = Confirm();
        Task<DialogAck?>? task = null;
        var background = new Thread(() => task = service.ShowAsync(dialog, CancellationToken.None));
        background.Start();
        background.Join();

        Assert.Null(_host.PresentThreadId); // not touched from the background thread
        _ui.RunAll();

        Assert.Equal(_ui.UiThreadId, _host.PresentThreadId);
        Press(dialog, 0);
        Assert.Same(DialogAck.Instance, await Completed(task!));
    }

    [Fact]
    public async Task TokenCancelled_ClosesTheActiveDialog_AndDropsTheQueuedOne_AC5()
    {
        var service = Service();
        using var activeSource = new CancellationTokenSource();
        using var queuedSource = new CancellationTokenSource();
        var (a, b) = (Confirm("A"), Confirm("B"));
        var activeTask = service.ShowAsync(a, activeSource.Token);
        var queuedTask = service.ShowAsync(b, queuedSource.Token);
        _ui.RunAll();
        Assert.Same(a, _host.Current);

        queuedSource.Cancel();
        activeSource.Cancel();
        _ui.RunAll();

        Assert.Null(await Completed(activeTask));
        Assert.Null(await Completed(queuedTask));
        Assert.Equal([a], _host.Presented); // B was never shown
        Assert.Null(_host.Current);
    }

    [Fact]
    public async Task TokenAlreadyCancelled_ReturnsNullWithoutShowing()
    {
        var service = Service();
        using var source = new CancellationTokenSource();
        source.Cancel();

        var task = service.ShowAsync(Confirm(), source.Token);
        _ui.RunAll();

        Assert.Null(await Completed(task));
        Assert.Empty(_host.Presented);
    }

    [Fact]
    public async Task CancelAll_CompletesActiveAndQueuedWithNull_AC9()
    {
        var service = Service();
        var first = service.ShowAsync(Confirm("A"), TestContext.Current.CancellationToken);
        var second = service.ShowAsync(Confirm("B"), TestContext.Current.CancellationToken);
        _ui.RunAll();

        service.CancelAll();
        _ui.RunAll();

        Assert.Null(await Completed(first));
        Assert.Null(await Completed(second));
        Assert.Null(_host.Current);
        Assert.Single(_host.Presented);
    }

    [Fact]
    public async Task ExceptionInAButton_CancelsTheDialog_AndIsLogged()
    {
        var service = Service();
        var logger = new ListLogger();
        var dialog = new ThrowingDialog(logger);
        var task = service.ShowAsync(dialog, TestContext.Current.CancellationToken);
        _ui.RunAll();

        Press(dialog, 0); // must not throw out of the command

        Assert.Null(await Completed(task));
        Assert.Single(logger.Errors);
        _ui.RunAll();
        Assert.Null(_host.Current);
    }

    [Fact]
    public async Task SecondCompletion_IsIgnored_FirstResultWins()
    {
        var service = Service();
        var dialog = Confirm();
        var task = service.ShowAsync(dialog, TestContext.Current.CancellationToken);
        _ui.RunAll();

        Press(dialog, 0);
        dialog.CancelCommand.Execute(null);
        Press(dialog, 0);

        Assert.Same(DialogAck.Instance, await Completed(task));
    }

    private sealed class ThrowingDialog : DialogViewModel<DialogAck>
    {
        public ThrowingDialog(ILogger logger)
            : base("t", "m", null, null, logger) =>
            SetButtons(CreateButton("Boom", () => throw new InvalidOperationException("boom"), isPrimary: true));
    }
}
