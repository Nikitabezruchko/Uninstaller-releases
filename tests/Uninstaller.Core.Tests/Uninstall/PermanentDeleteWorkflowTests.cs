using NSubstitute;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Uninstall.WorkflowFixture;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-055 / P-77 in the workflow: only the switched-off quarantine leads to a permanent deletion, nothing is asked. Fakes only (S-17).</summary>
public sealed class PermanentDeleteWorkflowTests
{
    private readonly WorkflowFixture _f = new();

    private void Arrange(long? size, bool useQuarantine = true, bool folder = true)
    {
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine", UseFileQuarantine = useQuarantine });
        _f.Settings = settings;
        _f.Scanner.ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var targets = call.Arg<ScanRequest>().Targets;
            var finding = Finding.Create(new Candidate(new FileSystemTarget(_f.Normalizer.Normalize(Roaming, PathInputKind.Literal).Value!, folder),
                FindingGroup.Files, [new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, targets.Primary.Program, Roaming)]),
                targets.Primary, targets, size);
            return new ScanResult(ScanStatus.Completed, [finding], [], [], [], false, new ScanSummary(1, 0, 0));
        });
    }

    private async Task<(UninstallSummary? Summary, RemovalPlan? Plan)> Execute()
    {
        var (session, scan) = await _f.RunAsync();
        var result = await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);
        var plan = _f.Executor.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRemovalExecutor.ExecuteAsync))
            .Select(c => (RemovalPlan)c.GetArguments()[0]!).SingleOrDefault();
        return (result.Summary, plan);
    }

    private int Questions => _f.Interaction.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IUninstallInteraction.AskAsync));

    [Theory]
    [InlineData(1L)]
    [InlineData(null)]
    [InlineData(50L << 30)]
    public async Task P92_QuarantineOn_AnySize_NothingIsAsked_QuarantineMode(long? size)
    {
        Arrange(size);
        var (session, scan) = await _f.RunAsync();
        var before = Questions;

        await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        Assert.Equal(before, Questions);
        Assert.Equal(QuarantineMode.Quarantine, Plan().Mode);
        Assert.Null(Plan().Consent);
    }

    // ---- P-77: the file quarantine switched off ----

    [Theory]
    [InlineData(1L, false)]
    [InlineData(null, false)]
    [InlineData(50L << 30, true)]
    public async Task P77_QuarantineOff_NeverAsks_TheSettingIsTheConsent(long? size, bool folder)
    {
        Arrange(size, useQuarantine: false, folder: folder);
        var (session, scan) = await _f.RunAsync();
        var before = Questions;

        await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        var plan = Plan();
        Assert.Equal(before, Questions);
        Assert.Equal(QuarantineMode.PermanentByUserChoice, plan.Mode);
        Assert.True(plan.Consent!.Assessment.QuarantineDisabled);
    }

    [Fact]
    public async Task P77_TheContentIsRecordedAtTheEndOfTheScan_NotAtTheRemoval()
    {
        Arrange(1, useQuarantine: false);
        _f.Files.AddFile(Roaming + @"\old", "1");
        var (session, scan) = await _f.RunAsync();
        _f.Files.AddFile(Roaming + @"\my notes.txt", "1"); // while the user looks at the list

        await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        var recorded = Plan().Consent!.Identities;
        Assert.True(recorded.ContainsKey(Roaming + @"\old"));
        Assert.False(recorded.ContainsKey(Roaming + @"\my notes.txt"));
    }

    [Fact]
    public async Task P77_QuarantineSwitchedOffAfterTheScan_NothingOfTheFilesIsRecorded()
    {
        Arrange(1);
        _f.Files.AddFile(Roaming + @"\old", "1");
        var (session, scan) = await _f.RunAsync();
        _f.Settings!.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine", UseFileQuarantine = false });

        await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        Assert.Empty(Plan().Consent!.Identities);
    }

    [Fact]
    public async Task P77_CancelledWhileRecordingTheContent_TheScanIsCancelled()
    {
        Arrange(1, useQuarantine: false);
        _f.Files.AddFile(Roaming + @"\old", "1");
        var session = _f.Start();
        _f.Files.OnOperation = (op, _) =>
        {
            if (op == FakeFileSystemOperation.GetQuarantineSourceIdentity)
            {
                session.CancelCurrentStep();
                Thread.Sleep(200); // the cancellation is delivered from the pool
            }
        };

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished!.End);
    }

    private RemovalPlan Plan() => (RemovalPlan)_f.Executor.ReceivedCalls()
        .Single(c => c.GetMethodInfo().Name == nameof(IRemovalExecutor.ExecuteAsync)).GetArguments()[0]!;

    [Fact]
    public async Task P77_UnreadableSettings_CountAsQuarantineOn()
    {
        Arrange(1, useQuarantine: false, folder: false);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(_ => throw new InvalidOperationException("not loaded"));
        _f.Settings = settings;

        var (_, plan) = await Execute();

        Assert.Equal(QuarantineMode.Quarantine, plan!.Mode);
        Assert.Null(plan.Consent);
    }

    [Fact]
    public async Task P77_QuarantineOff_CancelledBeforeTheRemoval_IsCancelledNotFailed()
    {
        Arrange(1, useQuarantine: false, folder: false);
        UninstallSession? current = null;
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(_ =>
        {
            current?.CancelCurrentStep();
            return new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine", UseFileQuarantine = false };
        });
        _f.Settings = settings;
        var (session, scan) = await _f.RunAsync();
        current = session;

        var result = await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Summary!.End);
        Assert.DoesNotContain(_f.Calls, c => c == "Execute");
    }

    [Fact]
    public async Task NoSettingsStore_IsQuarantine()
    {
        Arrange(1, useQuarantine: false);
        _f.Settings = null;

        var (_, plan) = await Execute();

        Assert.Equal(QuarantineMode.Quarantine, plan!.Mode);
    }
}
