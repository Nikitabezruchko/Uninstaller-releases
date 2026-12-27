using Microsoft.Extensions.Logging;
using NSubstitute;
using Uninstaller.App.Diagnostics;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Diagnostics;

/// <summary>F-086 AC-11..AC-14, FR-12, FR-14: what the reporter logs, shows and swallows (dialogs and files are fakes, S-17).</summary>
public sealed class ErrorReporterTests
{
    private const string LogsPath = @"C:\ProgramData\Uninstaller\logs";

    private readonly ListLogger<ErrorReporter> _log = new();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly ILogLocation _location = Substitute.For<ILogLocation>();
    private readonly FakeShellLauncher _shell = new();
    private readonly FileLoggerProvider _fileLog;
    private readonly List<DialogViewModel<DialogAck>> _shown = [];
    private readonly TaskCompletionSource<DialogAck?> _dialogOpen = new();

    public ErrorReporterTests()
    {
        _location.LogsPath.Returns(LogsPath);
        _fileLog = new FileLoggerProvider(new FakeFileSystem(), new NoLogDirectory(), TestClock.Create(), new StartupInfo("1", "os", true, true));
        _dialogs.ShowAsync(Arg.Any<DialogViewModel<DialogAck>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _shown.Add(call.Arg<DialogViewModel<DialogAck>>());
                return _dialogOpen.Task; // the dialog stays open
            });
    }

    private sealed class NoLogDirectory : ILogDirectory
    {
        public bool IsFolderUnsafe => false;

        public string? Prepare() => null;
    }

    private ErrorReporter Reporter(ErrorDialogGate? gate = null) =>
        new(_log, _dialogs, LocalizationService.Shared, _location, _shell, gate ?? new ErrorDialogGate(TestClock.Create()), _fileLog);

    private static Exception Thrown()
    {
        try
        {
            throw new InvalidOperationException("view model command failed");
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Fact]
    public void UiThreadException_IsLoggedCritical_AndTheDialogShowsTheLogsPath_AC11()
    {
        var error = Thrown();

        Reporter().Report(error, ErrorOrigin.UiThread);

        var critical = Assert.Single(_log.AtLevel(LogLevel.Critical));
        Assert.Same(error, critical.Exception);
        var dialog = Assert.IsType<ErrorDialogViewModel>(Assert.Single(_shown));
        Assert.Equal(LogsPath, dialog.LogsPath);
        Assert.Contains(LogsPath, dialog.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnobservedTaskException_IsLoggedAndShown_AC12()
    {
        Reporter().Report(new AggregateException(Thrown()), ErrorOrigin.UnobservedTask);

        Assert.Single(_log.AtLevel(LogLevel.Critical));
        Assert.Single(_shown);
    }

    [Fact]
    public void WhileTheDialogIsOpen_FurtherExceptionsAreOnlyLogged_AC13()
    {
        var reporter = Reporter();
        reporter.Report(Thrown(), ErrorOrigin.UiThread);

        for (var i = 0; i < 3; i++)
        {
            reporter.Report(Thrown(), ErrorOrigin.UiThread);
        }

        Assert.Equal(4, _log.AtLevel(LogLevel.Critical).Count);
        Assert.Single(_shown);
    }

    [Fact]
    public void SixExceptions_AreAllLogged_AndOnlyOneDialogIsShown_AC14()
    {
        var reporter = Reporter();

        for (var i = 0; i < 6; i++)
        {
            reporter.Report(Thrown(), ErrorOrigin.UiThread);
        }

        Assert.Equal(6, _log.AtLevel(LogLevel.Critical).Count);
        Assert.Single(_shown);
    }

    [Fact]
    public void ExceptionOfAnotherThread_IsLogged_ButNoDialogIsShown()
    {
        Reporter().Report(Thrown(), ErrorOrigin.OtherThread);

        Assert.Single(_log.AtLevel(LogLevel.Critical));
        Assert.Empty(_shown);
    }

    [Fact]
    public void ErrorInsideTheReporter_IsSwallowed_AndTheGateIsReleased()
    {
        _location.LogsPath.Returns(_ => throw new InvalidOperationException("no data directory"));
        var gate = new ErrorDialogGate(TestClock.Create());

        var exception = Record.Exception(() => Reporter(gate).Report(Thrown(), ErrorOrigin.UiThread));

        Assert.Null(exception);
        Assert.Contains(_log.Errors, e => e.Message.Contains("Reporting", StringComparison.Ordinal));
        Assert.True(gate.TryEnter()); // not stuck "open"
    }

    [Fact]
    public async Task ErrorDialog_OpenLogsStaysOpen_CloseCompletesIt()
    {
        var dialog = new ErrorDialogViewModel(LocalizationService.Shared, LogsPath, _shell);

        dialog.Buttons[0].Command.Execute(null);

        Assert.Equal([LogsPath], _shell.OpenedFolders);
        Assert.False(dialog.IsCompleted);
        Assert.True(dialog.Buttons[1].IsPrimary);
        dialog.Buttons[1].Command.Execute(null);
        Assert.Same(DialogAck.Instance, await dialog.Result);
    }
}
