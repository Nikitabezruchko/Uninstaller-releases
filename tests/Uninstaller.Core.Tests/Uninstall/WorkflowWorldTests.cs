using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>
/// F-054 end-to-end on fakes (S-17): the real registry uninstall method over <see cref="FakeProcessRunner"/>, the real catalog over the
/// fake registry, anchors, scanner with providers and guard, removal executor and quarantine.
/// </summary>
public sealed partial class WorkflowWorldTests
{
    private const string Roaming = @"C:\Users\u\AppData\Roaming";
    private const string Local = @"C:\Users\u\AppData\Local";
    private const string Install = @"C:\Program Files\Zephyr";
    private const string Uninstaller = Install + @"\unins000.exe";

    private readonly WorkflowWorld _w = new();
    private const string Exe = Install + @"\Zephyr.exe";
    private static readonly ProcessInstance Target = new(50, 100, 1, "user", Exe);

    private void PrepareProcesses(Action? beforeExitCheck = null)
    {
        AddZephyr();
        UninstallKeyBuilder.Machine64(_w.Registry, "Zephyr").Text("DisplayIcon", Exe);
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [Target] };
        _w.Processes.BeforeExitCheck = beforeExitCheck;
        _w.Interaction.AskAsync(Arg.Any<UninstallQuestion<ProcessAnswer>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _w.AskedAboutFailure = true;
            return _w.AfterFailure;
        });
    }

    [Fact]
    public async Task OnlyConfirmedExecutableOfCurrentUserReceivesRequest()
    {
        PrepareProcesses();
        _w.AddProgram("Other", "Other", @"C:\Program Files\Other", "other.exe");
        _w.Fs.AddFile(@"C:\Program Files\Other\Zephyr.exe");
        _w.Processes.Snapshot = _w.Processes.Snapshot with
        {
            Processes = [Target, Target with { Pid = 1 }, Target with { Pid = 2, Session = 2 }, Target with { Pid = 3, Sid = "foreign" },
                Target with { Pid = 4, Path = @"C:\Program Files\Other\Zephyr.exe" }, Target with { Pid = 5, Path = "" },
                Target with { Pid = 6, Path = @"C:\Windows\Zephyr.exe" }],
        };
        await _w.RunAsync("Zephyr");
        Assert.False(_w.AskedAboutFailure);
        Assert.Empty(_w.Processes.Requests);
        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Result == JournalResult.Ok);
    }

    /// <summary>BUG-027-01: VBoxSVC.exe is named by no record of VirtualBox, only its folder is known.</summary>
    [Fact]
    public async Task AHelperInTheInstallFolder_IsTerminated_NeighboursAreNot()
    {
        PrepareProcesses();
        _w.AddProgram("Quillon", "Quillon", Install + @"\Quillon", "other.exe");
        _w.Fs.AddFile(Install + @"\bin\Helper.exe").AddFile(Install + @"2\Helper.exe").AddFile(Install + @"\Quillon\Helper.exe");
        var helper = Target with { Pid = 60, Path = Install + @"\bin\Helper.exe" };
        _w.Processes.Snapshot = _w.Processes.Snapshot with
        {
            Processes = [helper, helper with { Pid = 61, Path = Install + @"2\Helper.exe" }, helper with { Pid = 62, Sid = "foreign" }],
        };

        await _w.RunAsync("Zephyr");
        Assert.Empty(_w.Processes.Terminations); // a folder with another program inside is not wholly its own

        _w.RemoveProgram("Quillon");
        await _w.RunAsync("Zephyr");

        Assert.Equal([helper], _w.Processes.Terminations);
    }

    /// <summary>P-91 S1-1: nobody is asked, so a subfolder that may be another program is left alone.</summary>
    [Theory]
    [InlineData(@"\Quillon\Helper.exe", false)] // a neighbour no record points to
    [InlineData(@"\bin\Quillon\Helper.exe", false)]
    [InlineData(@"\Helper.exe", true)]
    [InlineData(@"\bin\x64\Helper.exe", true)]
    [InlineData(@"\app-1.0.9\Helper.exe", true)]
    [InlineData(@"\2.4\bin\Helper.exe", true)]
    public async Task AHelperIsTerminatedOnlyWhereItsPlaceSpeaksForIt(string relative, bool own)
    {
        PrepareProcesses();
        _w.Fs.AddFile(Install + relative);
        var helper = Target with { Pid = 60, Path = Install + relative };
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [helper] };

        await _w.RunAsync("Zephyr");

        Assert.Equal(own ? [helper] : [], _w.Processes.Terminations);
        Assert.Equal(!own, Journaled("UnconfirmedExecutable"));
    }

    [Fact]
    public async Task UnknownMsiOwnerBeforeTerminationPreventsClose()
    {
        PrepareProcesses(AddUnreadableMsiOwner);
        await _w.RunAsync("Zephyr");
        Assert.NotEmpty(_w.Msi.Queries);
        Assert.Empty(_w.Processes.Terminations);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Result == JournalResult.Skipped
            && e.Target?.Path == Exe && e.Data["reason"] == "VerificationFailed");
    }

    [Fact]
    public async Task UnknownMsiOwnerAfterScanPreventsRemoval()
    {
        AddZephyr();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.RemoveProgram("Zephyr");
            return 0;
        };
        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        Assert.NotEmpty(scan.DefaultSelection);
        AddUnreadableMsiOwner();
        var before = _w.Mutations.All.Count;
        var summary = (await session.ExecuteAsync(scan.DefaultSelection, Ct)).Summary!;
        Assert.NotEmpty(_w.Msi.Queries);
        Assert.Equal("CatalogRefreshFailed", summary.Code);
        Assert.Null(summary.Removal);
        Assert.Equal(before, _w.Mutations.All.Count);
    }

    private void AddUnreadableMsiOwner()
    {
        const string code = "{1F28C004-79C2-4755-A6BC-84DBEFFACE12}";
        UninstallKeyBuilder.Machine64(_w.Registry, code).Program("Other", $"msiexec.exe /X{code}").Number("WindowsInstaller", 1);
        _w.Msi.Failure = new InvalidOperationException("MSI unavailable.");
    }

    [Fact]
    public async Task CancellingDuringFirstRequestPreventsAnotherRequest()
    {
        PrepareProcesses();
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [Target, Target with { Pid = 51 }] };
        var session = await _w.StartAsync("Zephyr");
        _w.Processes.OnTerminate = (_, _, ct) =>
        {
            session.CancelCurrentStep();
            ct.ThrowIfCancellationRequested();
            return CloseResult.Closed;
        };
        var result = await session.RunUntilScanAsync(Ct);
        Assert.Equal(WorkflowEnd.Cancelled, result.Finished?.End);
        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Empty(_w.Runner.Calls);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Result == JournalResult.Cancelled);
    }

    /// <summary>BUG-047-02: a process that did not close, and the answers to the question about it, one per asking.</summary>
    private List<ProcessInstance[]> PrepareRemaining(params Func<ProcessAnswer>[] answers)
    {
        PrepareProcesses();
        _w.Processes.OnTerminate = (_, _, _) => CloseResult.TimedOut;
        var asked = new List<ProcessInstance[]>();
        _w.Interaction.AskAsync(Arg.Any<UninstallQuestion<ProcessAnswer>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var question = Assert.IsType<ProcessesRemainingQuestion>(call[0]);
            asked.Add([.. question.Processes]);
            return asked.Count <= answers.Length ? answers[asked.Count - 1]() : ProcessAnswer.Cancel;
        });
        return asked;
    }

    private bool Journaled(string reason) => _w.Journal.Entries.Any(e => e.Kind == JournalActionKind.ProcessClose && e.Data["reason"] == reason);

    [Fact]
    public async Task Retry_AfterTheUserClosedIt_GoesOnWithoutAnotherQuestion_AC7()
    {
        var asked = PrepareRemaining(() =>
        {
            _w.Processes.Exited.Add(Target);
            return ProcessAnswer.Retry;
        });

        await _w.RunAsync("Zephyr");

        Assert.Single(asked);
        Assert.NotEmpty(_w.Runner.Calls);
        Assert.Equal([Target], _w.Processes.Terminations);
    }

    [Fact]
    public async Task Retry_StillAlive_AsksAgain_AC7()
    {
        var asked = PrepareRemaining(() => ProcessAnswer.Retry);

        await _w.RunAsync("Zephyr");

        Assert.Equal(2, asked.Count);
        Assert.Empty(_w.Runner.Calls);
        Assert.Equal([Target, Target], _w.Processes.Terminations);
    }

    /// <summary>The process ends by itself while the question is open; <paramref name="userAnswer"/> is what the user
    /// pressed in the same moment, null - nothing, the question answers itself.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(ProcessAnswer.Cancel)]
    public async Task EndedWhileAsked_GoesOn_UnlessTheUserCancelledFirst(ProcessAnswer? userAnswer)
    {
        PrepareRemaining();
        _w.Interaction.AskAsync(Arg.Any<UninstallQuestion<ProcessAnswer>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var question = Assert.IsType<ProcessesRemainingQuestion>(call[0]);
            var answer = new TaskCompletionSource<ProcessAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            question.Ended.Register(() => answer.TrySetResult(userAnswer ?? ProcessAnswer.Retry));
            _w.Processes.Exited.Add(Target);
            return answer.Task;
        });

        await _w.RunAsync("Zephyr");

        Assert.Equal(userAnswer is null, _w.Runner.Calls.Count > 0);
        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.True(Journaled("AlreadyExited"));
    }

    [Fact]
    public async Task RetryOnlyTargetsTheRemainingOriginalInstance()
    {
        var other = Target with { Pid = 51 };
        var asked = PrepareRemaining(() =>
        {
            _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [other, Target with { Pid = 52 }] };
            return ProcessAnswer.Retry;
        });
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [Target, other] };
        _w.Processes.OnTerminate = (_, _, _) => _w.Processes.Terminations.Count == 2 ? CloseResult.Refused : CloseResult.Closed;

        await _w.RunAsync("Zephyr");

        Assert.Equal([other], Assert.Single(asked));
        Assert.Equal([Target, other, other], _w.Processes.Terminations);
        Assert.NotEmpty(_w.Runner.Calls);
    }

    [Fact]
    public async Task Terminate_EndsOnlyTheShownInstance_AC8()
    {
        var asked = PrepareRemaining(() => ProcessAnswer.Retry);
        _w.Processes.OnTerminate = (_, _, _) => _w.Processes.Terminations.Count == 1 ? CloseResult.Refused : CloseResult.Closed;
        _w.Processes.Snapshot = _w.Processes.Snapshot with
        {
            Processes = [Target, Target with { Pid = 2, Session = 2 }, Target with { Pid = 3, Sid = "foreign" }],
        };

        await _w.RunAsync("Zephyr");

        Assert.Equal([Target, Target], _w.Processes.Terminations);
        Assert.Single(asked);
        Assert.NotEmpty(_w.Runner.Calls);
        Assert.True(Journaled("Terminated"));
    }

    [Theory]
    [InlineData("path")]
    [InlineData("sid")]
    [InlineData("session")]
    public async Task Terminate_ASubstitutedInstance_IsLeft_AndAskedAboutAgain_AC8(string changed)
    {
        var asked = PrepareRemaining(() =>
        {
            var other = changed switch
            {
                "path" => Target with { Path = Install + @"\other.exe" },
                "sid" => Target with { Sid = "foreign" },
                _ => Target with { Session = 2 },
            };
            _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [other] };
            return ProcessAnswer.Retry;
        });

        await _w.RunAsync("Zephyr");

        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Equal(2, asked.Count);
        Assert.Empty(_w.Runner.Calls);
        Assert.True(Journaled("Changed"));
    }

    [Fact]
    public async Task Terminate_ChecksOwnershipAgain_AnotherProgramInTheFolderKeepsIt_AC8()
    {
        var asked = PrepareRemaining(() =>
        {
            AddUnreadableMsiOwner();
            return ProcessAnswer.Retry;
        });

        await _w.RunAsync("Zephyr");

        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Equal(2, asked.Count);
        Assert.True(Journaled("VerificationFailed"));
    }

    [Fact]
    public async Task Terminate_CancelledDuringTheFirst_EndsNoMore_AC8()
    {
        var second = Target with { Pid = 51 };
        var asked = PrepareRemaining(() => ProcessAnswer.Retry);
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [Target, second] };
        var session = await _w.StartAsync("Zephyr");
        _w.Processes.OnTerminate = (_, _, _) =>
        {
            session.CancelCurrentStep();
            return CloseResult.Closed;
        };

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished?.End);
        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Empty(_w.Runner.Calls);
    }

    [Fact]
    public async Task StopWhileTheRemainingQuestionIsOpen_IsJournaled_NoRetry()
    {
        Uninstaller.Core.Uninstall.UninstallSession? session = null;
        PrepareRemaining(() =>
        {
            session!.CancelCurrentStep();
            return ProcessAnswer.Retry;
        });
        session = await _w.StartAsync("Zephyr");

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished?.End);
        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Result == JournalResult.Cancelled);
    }

    [Fact]
    public async Task Terminate_TheIdWasReused_TheNewProcessIsNotTouched_AC8()
    {
        var asked = PrepareRemaining(() =>
        {
            _w.Processes.Exited.Add(Target);
            _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [Target with { StartTimeUtcTicks = 200 }] };
            return ProcessAnswer.Retry;
        });

        await _w.RunAsync("Zephyr");

        Assert.Equal([Target], _w.Processes.Terminations);
        Assert.Single(asked);
        Assert.True(Journaled("AlreadyExited"));
    }

    [Fact]
    public async Task Terminate_NotGoneInTime_AndStopped_IsJournaledAsTimedOut()
    {
        PrepareRemaining(() => ProcessAnswer.Retry);
        var session = await _w.StartAsync("Zephyr");
        _w.Processes.OnTerminate = (_, _, _) =>
        {
            session.CancelCurrentStep();
            return CloseResult.TimedOut;
        };

        await session.RunUntilScanAsync(Ct);

        Assert.True(Journaled("TimedOut"));
    }

    /// <summary>BUG-047-01: the children of a Chromium program end after its main process.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a child listed before the main process has no window yet and is "Refused" at that moment
    public async Task ProcessesThatEndedWithTheMainOne_AreClosed(bool childFirst)
    {
        PrepareProcesses();
        var child = Target with { Pid = 51 };
        var other = Target with { Pid = 52 };
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = childFirst ? [child, Target, other] : [Target, child, other] };
        _w.Processes.OnTerminate = (process, _, _) =>
        {
            if (process != Target)
            {
                return CloseResult.Refused;
            }

            _w.Processes.Exited.UnionWith([Target, child, other]);
            return CloseResult.Closed;
        };

        await _w.RunAsync("Zephyr");

        Assert.False(_w.AskedAboutFailure);
        Assert.NotEmpty(_w.Runner.Calls);
        foreach (var pid in new[] { "51", "52" })
        {
            Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Result == JournalResult.Ok
                && e.Data["pid"] == pid && e.Data["reason"] == "AlreadyExited");
        }
    }

    [Fact]
    public async Task TheGraceIsSharedByAll_NotSpentByTheFirstOne()
    {
        PrepareProcesses();
        var first = Target with { Pid = 51 };
        var second = Target with { Pid = 52 };
        _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [first, second, Target] };
        _w.Processes.EndsWhenWaitedFor.UnionWith([first, second]);
        _w.Processes.OnTerminate = (process, _, _) => process == Target ? CloseResult.Closed : CloseResult.Refused;

        await _w.RunAsync("Zephyr");

        Assert.False(_w.AskedAboutFailure);
    }

    [Fact]
    public async Task AnEndedProcessIsNotCheckedAgainstTheCatalogAndGetsNoRequest()
    {
        PrepareProcesses(() =>
        {
            AddUnreadableMsiOwner(); // any revalidation would now fail
            _w.Processes.Exited.Add(Target);
        });

        await _w.RunAsync("Zephyr");

        Assert.Empty(_w.Processes.Terminations);
        Assert.Empty(_w.Msi.Queries);
        Assert.False(_w.AskedAboutFailure);
    }

    [Fact]
    public async Task ALiveProcessThatCannotBeReached_StaysUnconfirmed()
    {
        PrepareProcesses();
        _w.Processes.OnTerminate = (_, _, _) => CloseResult.Unavailable;

        await _w.RunAsync("Zephyr");

        Assert.True(_w.AskedAboutFailure);
        Assert.Empty(_w.Runner.Calls);
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("sid")]
    [InlineData("path")]
    [InlineData("owner")]
    [InlineData("link")]
    public async Task ChangedAfterSnapshotIsSkippedAndLogged(string change)
    {
        PrepareProcesses(() =>
        {
            if (change == "owner")
            {
                _w.AddProgram("Other", "Other", Install, "other.exe");
            }
            else if (change == "link")
            {
                _w.Fs.DeleteFile(Exe);
                _w.Fs.AddSymbolicLink(Exe, @"C:\Windows\Zephyr.exe", false);
            }
            else
            {
                var replacement = change switch
                {
                    "pid" => Target with { StartTimeUtcTicks = 101 },
                    "sid" => Target with { Sid = "foreign" },
                    _ => Target with { Path = Uninstaller },
                };
                _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [replacement, Target with { Pid = 99 }] };
            }
        });
        await _w.RunAsync("Zephyr");
        Assert.Empty(_w.Processes.Terminations);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.ProcessClose && e.Target?.Path == Exe
            && e.Result == JournalResult.Skipped && e.Data["reason"] is "Changed" or "S-05" or "S-06" or "UnsafePath" or "S-13" or "UnconfirmedExecutable");
    }

    [Theory]
    [InlineData(CloseResult.TimedOut, ProcessAnswer.Cancel, false)]
    [InlineData(CloseResult.Refused, ProcessAnswer.ContinueWithoutClosing, true)]
    public async Task OnlyExplicitDecisionAllowsContinuation(CloseResult result, ProcessAnswer after, bool runs)
    {
        PrepareProcesses();
        _w.AfterFailure = after;
        TimeSpan? wait = null;
        _w.Processes.OnTerminate = (_, timeout, _) => { wait = timeout; return result; };
        await _w.RunAsync("Zephyr");
        Assert.True(_w.AskedAboutFailure);
        Assert.Equal(TimeSpan.FromSeconds(5), wait);
        Assert.Equal(runs, _w.Runner.Calls.Count > 0);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void AddZephyr()
    {
        _w.AddProgram("Zephyr", "Zephyr", Install, $"\"{Uninstaller}\"");
        _w.Fs.AddFile(Uninstaller).AddFile(Install + @"\Zephyr.exe", "exe").AddFile(Roaming + @"\Zephyr\settings.json", "{}");
        _w.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zephyr", "Theme", RegistryValue.String("dark"));
    }

    private static string Describe(Finding f) => f.Target switch
    {
        FileSystemTarget t => t.Path.Value,
        RegistryKeyTarget k => $@"{k.Key.Hive}\{k.Key.OriginalSubKey}",
        _ => f.Target.ToString(),
    };

    [Fact]
    public async Task AC02_27_FindsDataByAnchorsTakenBeforeUninstall_JournalInOrder()
    {
        AddZephyr();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.RemoveProgram("Zephyr");
            _w.DeleteTree(Install);
            return 0;
        };

        var (session, result) = await _w.RunAsync("Zephyr");

        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var found = scan.All.Select(Describe).ToList();
        Assert.Contains(found, p => p.Equals(Roaming + @"\Zephyr", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(found, p => p.Equals(@"CurrentUser\Software\Zephyr", StringComparison.OrdinalIgnoreCase));

        var summary = (await session.ExecuteAsync(scan.DefaultSelection, Ct)).Summary!;
        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.False(_w.Fs.Exists(Roaming + @"\Zephyr"));

        var kinds = _w.Journal.Entries.Select(e => e.Kind).ToList();
        Assert.Equal(JournalActionKind.WorkflowStarted, kinds[0]);
        Assert.Equal(JournalActionKind.WorkflowFinished, kinds[^1]);
        Assert.Equal("Completed", _w.Journal.Entries[^1].Data["end"]);
        var started = kinds.IndexOf(JournalActionKind.UninstallerStarted);
        var finished = kinds.IndexOf(JournalActionKind.UninstallerFinished);
        var removal = kinds.IndexOf(JournalActionKind.RemovalStarted);
        Assert.True(0 < started && started < finished && finished < removal && removal < kinds.Count - 1, string.Join(", ", kinds));
        Assert.Contains(JournalActionKind.RemovalItemResult, kinds);
    }

    [Theory]
    [InlineData("ReleaseType", "Security Update")]
    [InlineData("ModifyPath", "MsiExec.exe /I{11111111-2222-3333-4444-555555555555}")]
    [InlineData("BundleCachePath", @"C:\Other\bundle.exe")]
    [InlineData("BundleVersion", "2.0.0")]
    public async Task ChangedRegistrationAfterJournalBlocksBothLaunchAndScan(string field, string replacement)
    {
        AddZephyr();
        var current = _w.Q.Settings.Current;
        _w.Q.Settings.Current.Returns(current with { SilentUninstall = true });
        var key = UninstallKeyBuilder.Machine64(_w.Registry, "Zephyr")
            .Text("UninstallString", $"\"{Uninstaller}\" /uninstall")
            .Text("BundleCachePath", Uninstaller).Text("BundleVersion", "1.0.0");
        _w.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.ReadAllBytes && _w.Journal.Entries.LastOrDefault()?.Kind == JournalActionKind.UninstallerStarted)
            {
                _w.Fs.OnOperation = null;
                key.Text(field, replacement);
            }
        };

        var (_, result) = await _w.RunAsync("Zephyr");
        Assert.Empty(_w.Runner.Calls);
        Assert.Null(result.Scan);
        Assert.Equal(NativeReason.VerificationFailed, result.Finished?.Native?.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AC07_ErrorThenSearchLeftovers_InstallFolderIsOwnFindingNotForeign(bool silent)
    {
        AddZephyr();
        var current = _w.Q.Settings.Current;
        _w.Q.Settings.Current.Returns(current with { SilentUninstall = silent });
        UninstallKeyBuilder.Machine64(_w.Registry, "Zephyr").Text("Inno Setup: Setup Version", "6.2.0");
        _w.Runner.OnRun = (_, _) => 1603;
        _w.Answers.Enqueue(UninstallerResultAnswer.SearchLeftovers);

        var (session, result) = await _w.RunAsync("Zephyr");

        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var install = scan.All.Where(f => Describe(f).StartsWith(Install, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(install);
        Assert.All(install, f =>
        {
            Assert.True(f.IsSelectable, f.ToString());
            Assert.False(f.Owner.IsAdditional);
            Assert.Null(f.SkipReason);
        });
        var summary = (await session.DeclineAsync())!;
        Assert.Equal(1603, summary.Native!.ExitCode);
        Assert.Equal(silent ? "/VERYSILENT /NORESTART" : "", Assert.Single(_w.Runner.Calls).Arguments);
        Assert.Equal(NativeOutcome.Error, summary.Native.Outcome);
    }

    [Fact]
    public async Task AC17_StopWaiting_AsksAndNeverKills()
    {
        AddZephyr();
        _w.Runner.Hold = true;
        var session = await _w.StartAsync("Zephyr");
        var phase = session.RunUntilScanAsync(Ct);
        await _w.Runner.Waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        session.CancelCurrentStep();
        var result = await phase.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await _w.Interaction.Received(1).AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.Equal(NativeOutcome.WaitStopped, result.Finished!.Native!.Outcome);
        Assert.Equal(1, _w.Runner.Alive);
        Assert.Single(_w.Runner.Calls);
    }

    /// <summary>F-091 FR-4 (S1-1): the package may still be there, so its folder is never searched, whatever the answer is.</summary>
    [Fact]
    public async Task Package_RemovalNotConfirmed_LeftoversAreNotSearched()
    {
        AddZephyr();
        _w.Runner.OnRun = (_, _) => 1603;
        _w.Answers.Enqueue(UninstallerResultAnswer.SearchLeftovers);
        await _w.Catalog.LoadAsync(Ct);
        var program = _w.Catalog.Current.Programs.Single(p => p.DisplayName == "Zephyr");
        var package = program with { Data = program.Data with { InstallerType = InstallerType.Scoop } };
        var snapshot = _w.Catalog.Current with { Programs = [.. _w.Catalog.Current.Programs.Select(p => p == program ? package : p)] };
        var session = _w.Workflow.TryStart(new UninstallRequest(package, snapshot, _w.Interaction))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Null(result.Scan);
        Assert.Equal(WorkflowEnd.FinishedByUser, result.Finished!.End);
    }

    private const string Lost = @"C:\Program Files\Orphan";

    private LostProgramFinder Finder() => new(new ProgramCatalogRefresh(_w.Catalog, new ListLogger<ProgramCatalogRefresh>()), _w.Anchors,
        new SafetyGuard(_w.Normalizer, _w.Env, _w.Fs, _w.Registry, _w.Q.Settings, [new ForeignRootRule()], new ListLogger<SafetyGuard>()),
        _w.Normalizer, _w.Fs, _w.Env, _w.Registry, _w.Users, _w.Services, _w.Tasks, _w.Processes, _w.Signatures, _w.Time, new ListLogger<LostProgramFinder>());

    private void AddLost(string folder = Lost, string mark = "unins000.exe")
    {
        _w.Fs.AddFile(folder + @"\app.exe", "app");
        _w.Fs.AddFile(folder + @"\" + mark, "x");
    }

    private async Task<string[]> FindLostAsync() => [.. (await Finder().FindAsync(Ct)).Programs.Select(p => p.Folder)];

    [Fact]
    public async Task Lost_FolderWithAnUninstallerAndNoOwner_IsFound()
    {
        AddZephyr();
        AddLost();
        AddLost(Local + @"\Programs\Quux", "uninstall.exe");
        AddLost(@"C:\Program Files\Bare", "readme.txt");

        Assert.Equal([Lost, Local + @"\Programs\Quux"], await FindLostAsync());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("owner-below")]
    [InlineData("name-elsewhere")]
    [InlineData("service")]
    [InlineData("task")]
    [InlineData("process")]
    [InlineData("run")]
    [InlineData("microsoft")]
    [InlineData("signer")]
    [InlineData("neighbour-in-use")]
    [InlineData("neighbour-owned")]
    [InlineData("other-session")]
    [InlineData("unknown-process")]
    [InlineData("service-dll")]
    [InlineData("protected-service")]
    [InlineData("shortcut")]
    [InlineData("desktop-shortcut")]
    [InlineData("app-paths")]
    [InlineData("com")]
    [InlineData("file-type")]
    [InlineData("path-variable")]
    [InlineData("other-user")]
    [InlineData("other-user-run")]
    [InlineData("same-name-elsewhere")]
    [InlineData("first-word")]
    [InlineData("changed-now")]
    [InlineData("fresh")]
    [InlineData("unreadable")]
    public async Task Lost_AnyDoubt_ExcludesTheFolder(string doubt)
    {
        AddLost();
        _w.Fs.AddDirectory(Lost + @"\sub");
        Assert.Equal([Lost], await FindLostAsync());

        Doubt(doubt);

        Assert.Empty(await FindLostAsync());
    }

    private void Doubt(string doubt)
    {
        switch (doubt)
        {
            case "owner":
                _w.AddProgram("Other", "Something else", Lost, @"""C:\x\u.exe""");
                break;
            case "owner-below":
                _w.AddProgram("Other", "Something else", Lost + @"\sub", @"""C:\x\u.exe""");
                break;
            case "name-elsewhere":
                _w.AddProgram("Other", "Orphan", @"D:\Orphan", @"""D:\Orphan\u.exe""");
                break;
            case "service":
                _w.Services.Add("orphan", ServiceKind.OwnProcess, $@"""{Lost}\app.exe"" -run");
                break;
            case "task":
                _w.Tasks.Add(@"\orphan", FakeTaskScheduler.Exec(@"%ProgramFiles%\Orphan\app.exe"));
                break;
            case "process":
                _w.Processes.Snapshot = _w.Processes.Snapshot with { Processes = [new(50, 100, 1, "user", Lost + @"\app.exe")] };
                break;
            case "run":
                const string run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
                _w.Registry.CreateKey(RegistryHive.CurrentUser, RegistryView.Registry64, run);
                _w.Registry.SetValue(RegistryHive.CurrentUser, RegistryView.Registry64, run, "orphan", new RegistryStringValue(Lost + @"\app.exe /tray"));
                break;
            case "signer": // a helper of an installed program ("Razer Inc." and "Razer USA Ltd.")
                UninstallKeyBuilder.Machine64(_w.Registry, "Synapse").Program("Synapse", @"""C:\x\u.exe""").Text("Publisher", "Razer Inc.");
                _w.Signatures.SignerOf(Lost + @"\unins000.exe").Returns("Razer USA Ltd.");
                break;
            case "neighbour-in-use":
                _w.Services.Add("orp", ServiceKind.OwnProcess, @"C:\Program Files\Orph\x64\Orph.exe");
                _w.Fs.AddFile(@"C:\Program Files\Orph\x64\Orph.exe");
                break;
            case "other-session":
                _w.Processes.OtherSessions.Add(Lost + @"\app.exe");
                break;
            case "unknown-process":
                _w.Processes.UnreadableNames.Add("app");
                break;
            case "service-dll":
                _w.Services.Add("orphan", ServiceKind.SharedProcess, @"C:\Windows\System32\svchost.exe -k x");
                SetText(RegistryHive.LocalMachine, @"SYSTEM\ControlSet001\Services\orphan\Parameters", "ServiceDll", Lost + @"\sub\x.dll");
                break;
            case "protected-service":
                _w.Services.Add("orphan", ServiceKind.OwnProcess, null);
                _w.Services.Unreadable.Add("orphan");
                SetText(RegistryHive.LocalMachine, @"SYSTEM\ControlSet001\Services\orphan", "ImagePath", Lost + @"\app.exe");
                break;
            case "shortcut":
                AddShortcut(Roaming + @"\Microsoft\Windows\Start Menu\Programs\Some\x.lnk", Lost + @"\app.exe");
                break;
            case "desktop-shortcut":
                AddShortcut(@"C:\Users\u\Desktop\x.lnk", Lost + @"\app.exe");
                break;
            case "app-paths":
                SetText(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\app.exe", "", Lost + @"\app.exe");
                break;
            case "com":
                SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\CLSID\{1}\InprocServer32", "", Lost + @"\app.exe");
                break;
            case "file-type":
                SetText(RegistryHive.CurrentUser, @"SOFTWARE\Classes\orph.file\shell\open\command", "", $@"""{Lost}\app.exe"" ""%1""");
                break;
            case "path-variable":
                SetText(RegistryHive.CurrentUser, "Environment", "Path", @"C:\x;" + Lost);
                break;
            case "other-user":
                SetText(OtherUser().Registry, RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\x", "InstallLocation", Lost);
                break;
            case "other-user-run":
                SetText(OtherUser().Registry, RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x", Lost + @"\app.exe");
                break;
            case "same-name-elsewhere":
                _w.Fs.AddFile(@"C:\Program Files (x86)\Orphan\b.exe");
                _w.Processes.OtherSessions.Add(@"C:\Program Files (x86)\Orphan\b.exe");
                break;
            case "first-word":
                _w.Fs.AddFile(@"C:\Program Files (x86)\Orphan-Agent\b.exe");
                _w.Processes.OtherSessions.Add(@"C:\Program Files (x86)\Orphan-Agent\b.exe");
                break;
            case "changed-now":
                _w.Fs.SetTimes(Lost, _w.Time.GetUtcNow().AddYears(-1), _w.Time.GetUtcNow());
                break;
            case "neighbour-owned":
                _w.Fs.AddFile(@"C:\Program Files\OrphanTools\a.exe");
                _w.AddProgram("Other", "Something else", @"C:\Program Files\OrphanTools", @"""C:\x\u.exe""");
                break;
            case "microsoft":
                _w.Signatures.SignerOf(Lost + @"\app.exe").Returns("Microsoft Corporation");
                break;
            case "fresh":
                _w.Fs.SetTimes(Lost, _w.Time.GetUtcNow(), _w.Time.GetUtcNow());
                break;
            case "unreadable":
                _w.Fs.DenyAccess(Lost + @"\sub");
                break;
        }
    }

    [Theory]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Program Files\Windows Defender")]
    [InlineData(@"C:\Program Files\Microsoft Office")]
    [InlineData(@"C:\Program Files\NVIDIA Corporation")]
    [InlineData(@"C:\Program Files\Games")]
    public async Task Lost_StandardAndSharedFolders_AreNeverOffered(string folder)
    {
        AddLost(folder);

        Assert.Empty(await FindLostAsync());
    }

    private void SetText(RegistryHive hive, string key, string name, string value) => SetText(_w.Registry, hive, key, name, value);

    private static void SetText(FakeRegistry registry, RegistryHive hive, string key, string name, string value)
    {
        registry.CreateKey(hive, RegistryView.Registry64, key);
        registry.SetValue(hive, RegistryView.Registry64, key, name, new RegistryStringValue(value));
    }

    private void AddShortcut(string path, string target) => _w.Fs.AddFile(path, ShortcutBytes.Build(target));

    private FakeSystem OtherUser(bool signedIn = true)
    {
        const string sid = "S-1-5-21-1-2-3-1002";
        var other = FakeSystem.CreateDefault("bob");
        _w.Fs.AddDirectory(@"C:\Users\bob");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid, "ProfileImagePath", @"C:\Users\bob");
        _w.Users.Open(sid).Returns(signedIn ? other.Registry : null);
        return other;
    }

    /// <summary>S1-4: the program may be theirs, and only their registry would tell.</summary>
    [Fact]
    public async Task Lost_AnotherUserIsSignedOut_SharedFoldersAreNotSearched()
    {
        AddLost();
        AddLost(Local + @"\Programs\Quux", "uninstall.exe");
        OtherUser(signedIn: false);

        var found = await Finder().FindAsync(Ct);

        Assert.True(found.SharedFoldersSkipped);
        Assert.Equal([Local + @"\Programs\Quux"], found.Programs.Select(p => p.Folder));
    }

    /// <summary>S2-1, S2-2: the program is elsewhere, but it works with the folder.</summary>
    [Theory]
    [InlineData(@"file.type\shell\open\command", "", @"""C:\Java\bin\javaw.exe"" -jar ""{0}\app.jar""")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\Java\bin\javaw.exe -jar ""{0}\app.jar""")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\Windows\System32\rundll32.exe ""{0}\app.dll"",Run")]
    [InlineData(@"file.type\shell\open\command", "", @"{0}\app.exe -x")]
    [InlineData(@"file.type\shell\open\command", "", @"{0}\app -x")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\x.exe -home ""{0}""")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\PROGRA~1\Orphan\app.exe ""%1""")]
    [InlineData(@"file.type\shell\open\command", "", @"""C:\PROGRA~1\ORPHAN~1\app.exe"" ""%1""")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\Java\bin\javaw.exe -jar C:\PROGRA~1\Orphan\app.jar")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\PROGRA~1\Java\javaw.exe -jar C:\PROGRA~1\Orphan\app.jar %1")]
    [InlineData(@"file.type\shell\open\command", "", @"cmd.exe /c cd /d {0} && app.exe")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\x.exe {0} %1")]
    [InlineData(@"file.type\shell\open\command", "", @"C:\Program Files\Common Files\..\Orphan\app.exe")]
    [InlineData(@"file.type\shell\open\command", "", @"""C:\Program Files\Common Files\a\..\..\Orphan\app.exe"" ""%1""")]
    [InlineData(@"file.type\shell\open\command", "", @"{0}\app.exe -c conf\..\my.ini")]
    [InlineData(@"CLSID\{{2}}\InprocServer32", "", @"{0}\lib")]
    [InlineData(@"file.type\shell\menu\shell\open\command", "", @"""{0}\app.exe"" ""%1""")]
    [InlineData(@".type\shell\open\command", "", @"""{0}\app.exe"" ""%1""")]
    [InlineData(@"Applications\app.exe\shell\open\command", "", @"""{0}\app.exe"" ""%1""")]
    [InlineData(@"Directory\Background\shell\x\command", "", @"""{0}\app.exe""")]
    [InlineData(@"SystemFileAssociations\.x\shell\x\command", "", @"""{0}\app.exe""")]
    [InlineData(@"CLSID\{{1}}\InprocServer32", "CodeBase", "file:///{0}/app.exe")]
    [InlineData(@"CLSID\{{1}}\InprocServer32\1.0.0.0", "CodeBase", "file:///{0}/app.exe")]
    public async Task Lost_LiveCommandOfAnyForm_ExcludesTheFolder(string key, string value, string text)
    {
        AddLost();
        key = @"SOFTWARE\Classes\" + key.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal);
        _w.Fs.AddFile(Lost + @"\lib.dll");
        _w.Fs.AddShortName(@"C:\Program Files", "PROGRA~1").AddShortName(Lost, "ORPHAN~1");
        if (key.Contains("CLSID", StringComparison.Ordinal))
        {
            SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\CLSID\{1}\InprocServer32", "", @"C:\Windows\System32\mscoree.dll");
        }

        var folder = value.Length == 0 ? Lost : Lost.Replace('\\', '/').Replace(" ", "%20", StringComparison.Ordinal);
        SetText(RegistryHive.LocalMachine, key, value, text.Replace("{0}", folder, StringComparison.Ordinal));

        Assert.Empty(await FindLostAsync());
    }

    /// <summary>S3-1: short names in a text that is started at every sign-in.</summary>
    [Fact]
    public async Task Lost_ShortNameInTheArgumentsOfRun_ExcludesTheFolder()
    {
        AddLost();
        _w.Fs.AddShortName(@"C:\Program Files", "PROGRA~1");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x", @"C:\Windows\System32\rundll32.exe C:\PROGRA~1\Orphan\ext.dll,Start");

        Assert.Empty(await FindLostAsync());
    }

    /// <summary>S2-1: only the arguments or the working folder of a shortcut name the folder.</summary>
    [Theory]
    [InlineData(0x20, @"-jar ""C:\Program Files\Orphan\app.jar""")]
    [InlineData(0x10, @"C:\Program Files\Orphan")]
    public async Task Lost_ShortcutOfAnotherProgramWithTheFolder_ExcludesIt(uint flag, string text)
    {
        AddLost();
        _w.Fs.AddFile(@"C:\Users\u\Desktop\x.lnk", ShortcutBytes.Build(@"C:\Java\bin\javaw.exe", (char)text.Length + text, extraFlags: 0x80 | flag));

        Assert.Empty(await FindLostAsync());
    }

    [Fact]
    public async Task Lost_ServiceThatRunsAnotherProgram_ExcludesTheFolder()
    {
        AddLost();
        _w.Services.Add("wrapped", ServiceKind.OwnProcess, @"C:\nssm\nssm.exe");
        SetText(RegistryHive.LocalMachine, @"SYSTEM\ControlSet001\Services\wrapped\Parameters", "Application", Lost + @"\app.exe");

        Assert.Empty(await FindLostAsync());
    }

    /// <summary>What a failed removal leaves behind is not a sign of life.</summary>
    [Fact]
    public async Task Lost_DeadShortcutsAndCommands_DoNotHideTheFolder()
    {
        AddLost();
        AddShortcut(Roaming + @"\Microsoft\Windows\Start Menu\Programs\x.lnk", Lost + @"\gone.exe");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\CLSID\{1}\LocalServer32", "", Lost + @"\gone.exe");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\a\shell\open\command", "", $@"""{Lost}\gone.exe"" ""%1""");
        _w.Fs.AddShortName(@"C:\Program Files", "PROGRA~1");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\c\shell\open\command", "", @"C:\PROGRA~1\Orphan\gone.exe ""%1""");
        SetText(RegistryHive.LocalMachine, @"SOFTWARE\Classes\b\shell\open\command", "", Lost + @"\gone.exe -x ""%1""");

        Assert.Equal([Lost], await FindLostAsync());
    }

    /// <summary>S1-1: only Windows itself may keep the library of a shared service closed (lmhosts, nsi).</summary>
    [Theory]
    [InlineData(@"@%SystemRoot%\system32\lmhsvc.dll,-101", true)]
    [InlineData("Some service", false)]
    public async Task Lost_ServiceWithClosedParameters_IsAnError_UnlessItIsOfWindows(string displayName, bool found)
    {
        const string key = @"SYSTEM\ControlSet001\Services\closed";
        AddLost();
        _w.Services.Add("closed", ServiceKind.SharedProcess, @"C:\Windows\System32\svchost.exe -k x");
        SetText(RegistryHive.LocalMachine, key, "DisplayName", displayName);
        SetText(RegistryHive.LocalMachine, key + @"\Parameters", "ServiceDll", Lost + @"\x.dll");
        _w.Registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry64, key + @"\Parameters");

        if (found)
        {
            Assert.Equal([Lost], await FindLostAsync());
        }
        else
        {
            await Assert.ThrowsAsync<SystemIoException>(() => Finder().FindAsync(Ct));
        }
    }

    [Fact]
    public async Task Lost_TaskThatCannotBeRead_IsAnError_NotAList()
    {
        AddLost();
        _w.Tasks.Add(@"\x", FakeTaskScheduler.Exec(@"C:\x.exe"));
        _w.Tasks.Unreadable.Add(@"\x");

        await Assert.ThrowsAsync<SystemIoException>(() => Finder().FindAsync(Ct));
    }

    [Fact]
    public async Task Lost_SignedByAnUnknownPublisher_IsStillFound()
    {
        AddZephyr();
        AddLost();
        _w.Signatures.SignerOf(Arg.Any<string>()).Returns("Vanished Software Ltd.");

        Assert.Equal([Lost], await FindLostAsync());
    }

    [Fact]
    public async Task Lost_ProgramListCannotBeRead_IsAnError_NotAList()
    {
        AddLost();
        _w.Services.ListFailure = new SystemIoException(IoErrorKind.Other, "services");

        await Assert.ThrowsAsync<SystemIoException>(() => Finder().FindAsync(Ct));
    }

    private async Task<(UninstallSession Session, WorkflowScan Scan)> ScanLostAsync()
    {
        var lost = Assert.Single((await Finder().FindAsync(Ct)).Programs);
        var request = await Finder().PrepareAsync(lost, _w.Interaction, null, Ct);
        var session = _w.Workflow.TryStart(request!)!;
        var result = await session.RunUntilScanAsync(Ct);
        return (session, result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}"));
    }

    [Fact]
    public async Task Lost_NothingIsTicked_TheChosenFolderGoesToQuarantine_AndTheRunIsJournaled()
    {
        AddLost();
        var (session, scan) = await ScanLostAsync();
        Assert.Empty(scan.DefaultSelection);
        var folder = scan.All.Single(f => Describe(f).Equals(Lost, StringComparison.OrdinalIgnoreCase));

        var summary = (await session.ExecuteAsync(new HashSet<FindingId> { scan.IdOf(folder) }, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.False(_w.Fs.Exists(Lost));
        Assert.Equal(1, summary.Removal!.Total.Counts[RemovalStatus.Quarantined]);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.WorkflowStarted);
        Assert.Empty(_w.Runner.Calls);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("owner-below")]
    [InlineData("name-elsewhere")]
    [InlineData("service")]
    [InlineData("process")]
    public async Task Lost_GetsAnOwnerAfterTheSearch_NothingIsRemoved_S14(string doubt)
    {
        AddLost();
        _w.Fs.AddDirectory(Lost + @"\sub");
        var (session, scan) = await ScanLostAsync();
        Doubt(doubt);

        var summary = (await session.ExecuteAsync(scan.Shown.ToHashSet(), Ct)).Summary!;

        Assert.Equal((WorkflowEnd.Failed, "LostHasOwner"), (summary.End, summary.Code));
        Assert.True(_w.Fs.Exists(Lost + @"\app.exe"));
    }

    [Fact]
    public async Task Lost_GetsAnOwnerBeforeTheSearch_IsRefused()
    {
        AddLost();
        var lost = Assert.Single((await Finder().FindAsync(Ct)).Programs);
        Doubt("owner");

        Assert.Null(await Finder().PrepareAsync(lost, _w.Interaction, null, Ct));
    }

    [Fact]
    public async Task AC24_ProgramInstalledBetweenScanAndRemoval_ItemSkippedByS05()
    {
        AddZephyr();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.RemoveProgram("Zephyr");
            return 0;
        };
        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var data = scan.All.Single(f => Describe(f).Equals(Roaming + @"\Zephyr", StringComparison.OrdinalIgnoreCase));
        Assert.True(data.IsSelectable);

        _w.Fs.AddFile(@"C:\Program Files\Foo\unins.exe");
        _w.AddProgram("Foo", "Foo", Roaming + @"\Zephyr", @"""C:\Program Files\Foo\unins.exe""");
        var summary = (await session.ExecuteAsync(new HashSet<FindingId> { scan.IdOf(data) }, Ct)).Summary!;

        var item = Assert.Single(summary.Removal!.Items);
        Assert.Equal(RemovalStatus.Skipped, item.Status);
        Assert.Equal("S-05", item.ReasonCode);
        Assert.True(_w.Fs.Exists(Roaming + @"\Zephyr\settings.json"));
    }

    [Fact]
    public async Task AC28_DiscordAndSteam_AllSelectableFindings_SteamUntouched()
    {
        const string discord = Local + @"\Discord";
        const string steam = @"C:\Program Files (x86)\Steam";
        const string game = steam + @"\steamapps\common\Bar";
        const string plugin = game + @"\discord-rpc.dll";
        const string valve = @"Software\Valve\Steam";
        _w.AddProgram("Discord", "Discord", discord, $"\"{discord}\\Update.exe\" --uninstall");
        _w.Fs.AddFile(discord + @"\Update.exe").AddFile(discord + @"\app-1.0\Discord.exe")
            .AddFile(Roaming + @"\discord\settings.json", "{}");
        _w.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Discord", "InstallDir", RegistryValue.String(discord));
        _w.AddProgram("Steam", "Steam", steam, $"\"{steam}\\uninstall.exe\"");
        _w.AddProgram("Steam App 1", "Bar", game, $"\"{steam}\\steam.exe\" steam://uninstall/1");
        _w.Fs.AddFile(steam + @"\steam.exe").AddFile(steam + @"\uninstall.exe").AddFile(game + @"\Bar.exe").AddFile(plugin, "rpc");
        _w.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, valve, "Plugin", RegistryValue.String(plugin));
        _w.ProposedFile = plugin;
        _w.Runner.OnRun = (_, _) =>
        {
            _w.RemoveProgram("Discord");
            _w.DeleteTree(discord);
            return 0;
        };

        var (session, result) = await _w.RunAsync("Discord");

        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var selectable = scan.All.Select((f, i) => (f, i)).Where(p => p.f.IsSelectable).ToList();
        Assert.Contains(_w.Q.GuardLog.Entries, e => e.Message.Contains("S-05", StringComparison.Ordinal)
            && e.Message.Contains(plugin, StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(selectable);
        Assert.DoesNotContain(selectable, p => Describe(p.f).StartsWith(steam, StringComparison.OrdinalIgnoreCase)
            || Describe(p.f).Contains("Valve", StringComparison.OrdinalIgnoreCase));
        var mutationsBefore = _w.Mutations.All.Count;

        var summary = (await session.ExecuteAsync(selectable.Select(p => new FindingId(p.i)).ToHashSet(), Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.True(_w.Mutations.All.Count > mutationsBefore);
        Assert.False(_w.Fs.Exists(Roaming + @"\discord"));
        Assert.True(_w.Fs.Exists(plugin));
        Assert.Empty(_w.Q.MutationsUnder(steam));
        Assert.Empty(_w.Q.MutationsUnder(@"HKCU\" + valve));
        Assert.Equal(RegistryValue.String(plugin), _w.Registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, valve, "Plugin"));
    }

    /// <summary>F-046 through F-054: the package is removed once, nothing is started and the leftover search runs.</summary>
    [Fact]
    public async Task StoreApp_IsRemovedByThePackageService_AndTheScanFollows()
    {
        const string family = "Contoso.Notes_8wekyb3d8bbwe";
        const string fullName = "Contoso.Notes_1.0.0.0_x64__8wekyb3d8bbwe";
        _w.Packages.Entries =
        [
            new(new PackageInfo(fullName, "Contoso.Notes", family, "CN=Contoso", new Version(1, 0, 0, 0), PackageArchitecture.X64,
                PackageKind.Main, PackageSignature.Store, PackageHealth.Ok, "Contoso Notes", "Contoso",
                @"C:\Program Files\WindowsApps\" + fullName, null, null), fullName, null),
        ];
        _w.Remover.OnRemove = _ => _w.Packages.Entries = [];

        var (_, result) = await _w.RunAsync("Contoso Notes");

        Assert.NotNull(result.Scan);
        Assert.Equal([fullName], _w.Remover.Requests);
        Assert.Empty(_w.Runner.Calls);
    }

    /// <summary>The fake world of the workflow.</summary>
    private sealed class WorkflowWorld
    {
        private readonly AutoClock _clock = new();

        public WorkflowWorld()
        {
            Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            Registry.AddControlSet();
            Normalizer = new PathNormalizer(Env, Fs);
            var reader = new RegistryUninstallReader(Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
            var checker = new InstallPathChecker(Normalizer, Env, Fs, new ListLogger<InstallPathChecker>());
            Catalog = new ProgramCatalog(
                [new HolderSource(this), new RegistryProgramSource(reader), new StoreProgramSource(Packages, TestClock.Create(), new ListLogger<StoreProgramSource>())],
                [new MsiEnricher(Msi, new ListLogger<MsiEnricher>())],
                [new BuiltInProgramClassifier(), new NamedLauncher()], checker, TestClock.Create(),
                new ListLogger<ProgramCatalog>());
            var components = Substitute.For<IAnchorContributor>();
            components.Id.Returns("msi-folder");
            components.ContributeToTarget(Arg.Any<InstalledProgram>(), Arg.Any<CatalogSnapshot>())
                .Returns(call => ComponentFolder is { } folder && call.Arg<InstalledProgram>().DisplayName == folder.Program
                    ? new TargetContribution([], [folder.Path])
                    : TargetContribution.None);
            components.ContributeForeignRoots(Arg.Any<CatalogSnapshot>()).Returns(_ => Library is { } library
                ? [new ForeignRootContribution(ProgramIds.LauncherRoots(library.Owner), library.Path)]
                : []);
            Anchors = new AnchorService(Normalizer, Env, Fs, Registry, Packages, Q.Settings, [components], new ListLogger<AnchorService>());
            var guard = new SafetyGuard(Normalizer, Env, Fs, Registry, Q.Settings,
                [new ForeignRootRule(), new SharedFileRule(Registry, Normalizer, new ListLogger<SharedFileRule>())], Q.GuardLog);
            var paths = new RegistryValuePathReader(Normalizer);
            var extra = Substitute.For<IFindingProvider>();
            extra.Id.Returns("proposedFile");
            extra.Groups.Returns([FindingGroup.Files]);
            extra.ScanAsync(Arg.Any<ScanContext>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                OnScan?.Invoke();
                if (ProposedReference is { } reference)
                {
                    var above = new FileSystemTarget(Normalizer.Normalize(reference.Folder, PathInputKind.Literal).Value!, true);
                    var token = new Evidence(EvidenceKind.NameToken, Confidence.Low, call.Arg<ScanContext>().Targets.Primary.Program, reference.Folder);
                    return new[] { new Candidate(above, FindingGroup.Files, [token], [Normalizer.Normalize(reference.Path, PathInputKind.Literal).Value!]) };
                }

                if (ProposedSave is { } save)
                {
                    var saved = new FileSystemTarget(Normalizer.Normalize(save, PathInputKind.Literal).Value!, true);
                    var proof = new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, call.Arg<ScanContext>().Targets.Primary.Program, save);
                    return new[] { new Candidate(saved, FindingGroup.Saves, [proof]) };
                }

                if (ProposedFile is not { } path)
                {
                    return Array.Empty<Candidate>();
                }

                var file = new FileSystemTarget(Normalizer.Normalize(path, PathInputKind.Literal).Value!, false);
                var evidence = new Evidence(EvidenceKind.NameToken, Confidence.Low, call.Arg<ScanContext>().Targets.Primary.Program, path);
                return new[] { new Candidate(file, FindingGroup.Files, [evidence]) };
            });
            var scanner = new LeftoverScanner(
                [extra, new FileLeftoverProvider(Env, Fs, Registry, Normalizer, new ListLogger<FileLeftoverProvider>()),
                 new RegistryLeftoverProvider(Registry, Fs, Env, Normalizer, paths, new ListLogger<RegistryLeftoverProvider>()),
                 new ServiceLeftoverProvider(Services, Fs, Env, Normalizer, new ListLogger<ServiceLeftoverProvider>()),
                 new TaskLeftoverProvider(Tasks, Fs, Env, Normalizer, new ListLogger<TaskLeftoverProvider>()),
                 new ShortcutLeftoverProvider(Env, Fs, Normalizer, new ListLogger<ShortcutLeftoverProvider>())],
                guard, Q.Settings, new FolderConsolidator(Fs, Registry, Env, Normalizer, paths, new ListLogger<FolderConsolidator>()),
                new ScanOptions(2), Q.Clock, new ListLogger<LeftoverScanner>());
            var executor = new RemovalExecutor(Fs, Registry, Env, Normalizer, guard, Q.CreateStore(), Journal,
                [new FileRemovalHandler(), new RegistryRemovalHandler()], new ListLogger<RemovalExecutor>());
            var method = new RegistryUninstallMethod(Fs, Env, Registry, Runner, new HookJournal(Journal, this), _clock, new ListLogger<RegistryUninstallMethod>(), Q.Settings, Msi, Packages, Remover);
            var refresh = new HookRefresh(new ProgramCatalogRefresh(Catalog, new ListLogger<ProgramCatalogRefresh>()), this);
            var anchoring = new Anchoring(Anchors, this);
            var step = new CloseProcessesStep(Processes, Fs, guard, refresh, anchoring, Journal, new ListLogger<CloseProcessesStep>());
            Workflow = new UninstallWorkflow([method], [step], anchoring, refresh,
                scanner, executor, Journal, TimeProvider.System, new ListLogger<UninstallWorkflow>(), Q.Settings, Fs,
                new ForcedUninstallGuard(method));
            Interaction.AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>())
                .Returns(_ => Answers.Count > 0 ? Answers.Dequeue() : UninstallerResultAnswer.Finish);
        }

        public QuarantineWorld Q { get; } = new();

        public FakeFileSystem Fs => Q.Fs;

        public FakeRegistry Registry => Q.System.Registry;

        public FakeSystemEnvironment Env => Q.System.Environment;

        public MutationLog Mutations => Q.Mutations;

        public RecordingJournal Journal => Q.Journal;

        public PathNormalizer Normalizer { get; }

        public ProgramCatalog Catalog { get; }

        public AnchorService Anchors { get; }

        public FakeProcessRunner Runner { get; } = new();
        public FakeProcessManager Processes { get; } = new();
        public FakeServiceManager Services { get; } = new();
        public IUserRegistries Users { get; } = Substitute.For<IUserRegistries>();
        public FakeTaskScheduler Tasks { get; } = new();
        public IFileSignatureReader Signatures { get; } = Substitute.For<IFileSignatureReader>();
        public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow.AddYears(1));
        public FakeMsiInstaller Msi { get; } = new();
        public FakePackageManager Packages { get; } = new();
        public FakePackageRemover Remover { get; } = new();
        public bool AskedAboutFailure { get; set; }
        public ProcessAnswer AfterFailure { get; set; }
        public string? ProposedFile { get; set; }
        public string? ProposedSave { get; set; }
        public (string Folder, string Path)? ProposedReference { get; set; }
        public Action? OnIndex { get; set; }
        public Action? OnScan { get; set; }
        public bool FailIndex { get; set; }
        public Action? OnRefresh { get; set; }
        public Action? OnUninstallerFinished { get; set; }
        public IProgress<WorkflowEvent>? Events { get; set; }
        public (string Program, string Path)? ComponentFolder { get; set; }

        /// <summary>A library of a launcher or the folder of a package manager: a hidden holder record with a foreign root.</summary>
        public (string Owner, string Path)? Library { get; set; }

        public IUninstallInteraction Interaction { get; } = Substitute.For<IUninstallInteraction>();

        public Queue<UninstallerResultAnswer> Answers { get; } = new();

        public UninstallWorkflow Workflow { get; }

        public void AddProgram(string key, string name, string location, string uninstall) =>
            UninstallKeyBuilder.Machine64(Registry, key).Program(name, uninstall).Text("InstallLocation", location);

        public void RemoveProgram(string key) => Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{key}");

        /// <summary>What an uninstaller does to its own folder.</summary>
        public void DeleteTree(string path)
        {
            var entries = Fs.EnumerateRecursive(path).ToList();
            foreach (var file in entries.Where(e => !e.IsDirectory))
            {
                Fs.DeleteFile(file.Path);
            }

            foreach (var folder in entries.Where(e => e.IsDirectory).OrderByDescending(e => e.Path.Length))
            {
                Fs.DeleteEmptyDirectory(folder.Path);
            }

            Fs.DeleteEmptyDirectory(path);
        }

        public async Task<UninstallSession> StartAsync(string name)
        {
            await Catalog.LoadAsync(Ct);
            var snapshot = Catalog.Current;
            // The registry entry: a Store package may carry the same name (F-057, "Microsoft Edge").
            var named = snapshot.Programs.Where(p => p.DisplayName == name).ToList();
            var program = named.Count == 1 ? named[0] : named.Single(p => p.SourceId == RegistryProgramSource.SourceId);
            return Workflow.TryStart(new UninstallRequest(program, snapshot, Interaction, Events)) ?? throw new InvalidOperationException("busy");
        }

        public async Task<(UninstallSession Session, PhaseOneResult Result)> RunAsync(string name)
        {
            var session = await StartAsync(name);
            return (session, await session.RunUntilScanAsync(Ct));
        }
    }

    private sealed class HolderSource(WorkflowWorld world) : IProgramSource
    {
        public string Id => "holders";

        public Task<SourceReadResult> ReadAsync(CancellationToken ct)
        {
            IReadOnlyList<ProgramRecord> records = world.Library is { } library
                ? [new ProgramRecord(ProgramIds.LauncherRoots(library.Owner), Id, null, 20,
                    new ProgramData { LauncherId = library.Owner, LauncherRole = LauncherRole.RootsHolder }, [])]
                : [];
            return Task.FromResult(new SourceReadResult(records, new SourceStatus(SourceState.Loaded, null)));
        }
    }

    private sealed class NamedLauncher : IProgramClassifier
    {
        public ProgramClassification Classify(InstalledProgram program, ClassificationContext context) =>
            new(program.DisplayName == "Acme Launcher" ? ProgramTraits.Launcher : ProgramTraits.None);
    }

    private sealed class HookRefresh(ICatalogRefresh inner, WorkflowWorld world) : ICatalogRefresh
    {
        public Task<CatalogSnapshot> RefreshAsync(CancellationToken ct)
        {
            world.OnRefresh?.Invoke();
            return inner.RefreshAsync(ct);
        }
    }

    private sealed class HookJournal(IJournal inner, WorkflowWorld world) : IJournal
    {
        public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry.Kind == JournalActionKind.UninstallerFinished)
            {
                world.OnUninstallerFinished?.Invoke();
            }

            return inner.WriteAsync(entry, cancellationToken);
        }

        public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(fromUtc, toUtc, cancellationToken);
    }

    /// <summary>The real anchors; the index can be made to fail.</summary>
    private sealed class Anchoring(AnchorService inner, WorkflowWorld world) : IAnchorService
    {
        public Task<RemovalTargets> CaptureTargetsAsync(CatalogSnapshot snapshot, ProgramId primary, IReadOnlyList<ProgramId> additional,
            CancellationToken ct) => inner.CaptureTargetsAsync(snapshot, primary, additional, ct);

        public Task<ForeignInstallIndex> BuildIndexAsync(CatalogSnapshot snapshot, RemovalTargets targets, CancellationToken ct)
        {
            world.OnIndex?.Invoke();
            return world.FailIndex ? throw new InvalidOperationException("index") : inner.BuildIndexAsync(snapshot, targets, ct);
        }

        public Task<ForeignInstallIndex> BuildForeignOnlyIndexAsync(CatalogSnapshot snapshot, CancellationToken ct) =>
            inner.BuildForeignOnlyIndexAsync(snapshot, ct);
    }

    /// <summary>Delays of the uninstall-entry poll elapse at once.</summary>
    private sealed class AutoClock : TimeProvider
    {
        private readonly FakeTimeProvider _inner = TestClock.Create();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            _inner.Advance(dueTime);
            return timer;
        }
    }
}
