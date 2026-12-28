using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Report;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Reports;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;

namespace Uninstaller.App.Tests.Screens.Report;

public sealed class ReportTests : IDisposable
{
    private readonly UninstallRig _rig = new();
    private readonly IReportTransport _transport = Substitute.For<IReportTransport>();
    private readonly IReportFiles _files = Substitute.For<IReportFiles>();
    private readonly IReportPicker _picker = Substitute.For<IReportPicker>();
    private readonly ReportService _report;

    public ReportTests()
    {
        var time = new FakeTimeProvider();
        var sender = new ReportSender(_transport, ReportConfig.Create("https://receiver.example.com/report", "1.0.0"));
        var data = new DataDirectory(_rig.Files, _rig.System.Environment, time, NullLogger<DataDirectory>.Instance);
        var journal = Substitute.For<IJournal>();
        journal.ReadAsync(default, default, TestContext.Current.CancellationToken).ReturnsForAnyArgs(JournalReadResult.Empty);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(_rig.Settings);
        var context = new ReportContext(_rig.Shell, _rig.L, settings, new StartupInfo("1.0.0", "Windows", true, true),
            () => _rig.Coordinator, () => _rig.BatchCoordinator);
        var form = new ReportFormViewModel(sender, _files, _picker, _rig.System.Environment,
            () => new PersonalDataMasker(ReportIdentity.From(_rig.System.Environment, _rig.Files)), _rig.L, time, NullLogger.Instance);
        _report = new ReportService(context, new ReportCollector(_rig.Files, data, journal, time), form, _rig.L, _rig.Ui,
            NullLogger<ReportService>.Instance, NullLogger<DialogService>.Instance);
    }

    public void Dispose() => _rig.Dispose();

    private async Task<ReportFormViewModel> OpenAsync()
    {
        _ = _report.OpenCommand.ExecuteAsync(null);
        await _rig.UntilAsync(() => _report.Host.Current is ReportDialogViewModel);
        return ((ReportDialogViewModel)_report.Host.Current!).Form;
    }

    private string SavedDetails()
    {
        var zip = (ReadOnlyMemory<byte>)_files.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IReportFiles.SaveNew)).GetArguments()[2]!;
        using var archive = new ZipArchive(new MemoryStream(zip.ToArray()), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry("report.txt")!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task F094_AC1_AC4_DuringARemoval_TheWindowOpens_TheRunGoesOn_AndIsDescribed()
    {
        _rig.DiscordAndSteam();
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsSelection);
        _rig.ItemGate = new TaskCompletionSource();
        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.StopRemovalCommand.CanExecute(null) && _rig.ItemsStarted == 1);
        var closing = flow.ConfirmCloseAsync(); // a question of the scenario is on screen
        var question = await _rig.DialogAsync<CloseDuringUninstallViewModel>();

        var form = await OpenAsync();
        form.Description = "не удаляется";
        await form.SaveCommand.ExecuteAsync(null);

        Assert.Same(question, _rig.Host.Current);
        Assert.False(closing.IsCompleted);
        var details = SavedDetails();
        Assert.Contains("Program: Discord", details, StringComparison.Ordinal);
        Assert.Contains($"Removal progress: {flow.RemovalDone} of {flow.RemovalTotal}", details, StringComparison.Ordinal);
        Assert.Contains("Stage: Removal", details, StringComparison.Ordinal);
        Assert.Contains("on this stage for 00:", details, StringComparison.Ordinal);
        Assert.Contains("Open question: CloseDuringUninstallViewModel", details, StringComparison.Ordinal);
        Assert.Contains("[x]", details, StringComparison.Ordinal);
        Assert.False(_rig.ItemGate.Task.IsCompleted);

        form.CancelCommand.Execute(null);
        await _rig.UntilAsync(() => !_report.IsOpen);
        Assert.Same(question, _rig.Host.Current);
        question.CancelCommand.Execute(null);
        await _rig.UntilAsync(() => closing.IsCompleted);
        _rig.ItemGate.SetResult();
        await _rig.UntilAsync(() => flow.IsSummary);
    }

    // The real window: the templates load, everything below the report is off, the button lies over its place in the side panel.
    [Fact]
    public void F094_AC1_InTheWindow_TheQuestionBelowIsOff_AndTheButtonStaysAbove()
    {
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var window = new MainWindow(_rig.Shell, Substitute.For<IDialogService>(), report: _report);
            QuietWindow.Apply(window);
            window.Show();
            try
            {
                WpfHost.Pump();
                var button = (Button)window.FindName("ReportButton");
                var slot = (FrameworkElement)window.FindName("ReportSlot");
                var lower = (FrameworkElement)window.FindName("Lower");
                var body = (UIElement)window.FindName("Body");
                Assert.True(button.IsVisible);
                Assert.Equal(slot.TranslatePoint(default, body), button.TranslatePoint(default, body));
                Assert.Equal(slot.ActualWidth, button.ActualWidth);
                var caption = (TextBlock)window.FindName("ReportButtonText");
                foreach (var language in Enum.GetValues<AppLanguage>()) // two lines at most in every language
                {
                    caption.Text = ProgramTestData.Localizer(language)["Report.Button"];
                    caption.Measure(new Size(button.ActualWidth - 10, double.PositiveInfinity));
                    Assert.True(caption.DesiredSize.Height <= button.ActualHeight, $"{language}: {caption.DesiredSize} in {button.ActualWidth}x{button.ActualHeight}");
                }

                _rig.Shell.IsSidebarEnabled = false; // a removal is running
                Assert.True(button.IsEnabled);
                button.Command.Execute(null);
                _rig.Ui.RunAll();
                WpfHost.Pump();

                Assert.False(lower.IsEnabled);
                var layer = (DialogHostView)window.FindName("ReportLayer");
                Assert.True(layer.IsVisible);
                Assert.True(layer.IsEnabled);
                var form = ((ReportDialogViewModel)_report.Host.Current!).Form;
                Assert.Contains(Descendants(layer).OfType<TextBox>(), t => t.AcceptsReturn);
                Assert.DoesNotContain(Descendants(layer).OfType<Button>(), b => b.IsDefault);

                // A question that appears while the report is open: it waits, unanswered and without the focus.
                var question = new ConfirmDialogViewModel(_rig.L, "title", "message", "yes");
                var answer = _rig.DialogsService.ShowAsync(question);
                _rig.Ui.RunAll();
                WpfHost.Pump();
                var below = (DialogHostView)window.FindName("DialogLayer");
                Assert.Same(question, _rig.Host.Current);
                Assert.False(answer.IsCompleted);
                Assert.False(below.IsKeyboardFocusWithin);
                Assert.False(below.IsEnabled);

                form.CancelCommand.Execute(null);
                _rig.Ui.RunAll();
                for (var i = 0; i < 100 && _report.IsOpen; i++)
                {
                    Thread.Sleep(5); // the answer is delivered off this thread and comes back through the dispatcher
                    WpfHost.Pump();
                    _rig.Ui.RunAll();
                }

                Assert.True(lower.IsEnabled);
                Assert.True(below.IsEnabled);
                Assert.Same(question, _rig.Host.Current);
                Assert.False(answer.IsCompleted);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }

    [Fact]
    public async Task F094_AC2_EmptyTextCannotBeSent_AndOnlySendUsesTheNetwork()
    {
        _picker.ReadClipboardImage().Returns((System.Windows.Media.Imaging.BitmapSource?)null);
        var form = await OpenAsync();

        form.Description = "  ";
        Assert.False(form.SendCommand.CanExecute(null));
        form.Description = "что-то сломалось";
        await form.PasteCommand.ExecuteAsync(null);
        await form.SaveCommand.ExecuteAsync(null);
        form.CancelCommand.Execute(null);
        await _rig.UntilAsync(() => !_report.IsOpen);

        Assert.Empty(_transport.ReceivedCalls());
        Assert.Equal("что-то сломалось", (await OpenAsync()).Description);
    }

    [Fact]
    public async Task F094_AC6_AFailureKeepsTheInput_ASuccessShowsTheNumber()
    {
        var form = await OpenAsync();
        form.Description = "x";

        await form.SendCommand.ExecuteAsync(null);

        Assert.Equal(_rig.L["Report.Error.NoConnection"], form.Status);
        Assert.Equal("x", form.Description);
        Assert.True(form.SendCommand.CanExecute(null));

        _transport.PostAsync(default!, default, default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(new ReportResponse(201, """{"id":"R-1"}"""));
        await form.SendCommand.ExecuteAsync(null);

        Assert.Equal(_rig.L.Format("Report.Sent", "R-1"), form.Status);
        Assert.False(form.SendCommand.CanExecute(null));
    }
}
