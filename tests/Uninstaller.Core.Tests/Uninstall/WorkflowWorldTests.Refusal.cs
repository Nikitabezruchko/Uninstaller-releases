using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-057 "the uninstaller refused" (FR-7..FR-13) on the real anchors, search and executor. Fakes only (S-17).</summary>
public sealed partial class WorkflowWorldTests
{
    private const string MicrosoftDir = @"C:\Program Files (x86)\Microsoft";
    private const string EdgeDir = MicrosoftDir + @"\Edge\Application";
    private const string EdgeSetup = EdgeDir + @"\130.0.1\Installer\setup.exe";
    private const string WebViewDir = MicrosoftDir + @"\EdgeWebView\Application";
    private const string EdgeUpdateDir = MicrosoftDir + @"\EdgeUpdate";
    private const string EdgeCoreDir = MicrosoftDir + @"\EdgeCore";
    private const string EdgeKey = UninstallKeyBuilder.MachineRoot + @"\Microsoft Edge";

    private void AddEdgeWorld()
    {
        void Add(string key, string name, string location, string uninstall)
        {
            var builder = UninstallKeyBuilder.Machine64(_w.Registry, key).Program(name, uninstall).Text("InstallLocation", location)
        .Text("Publisher", "Microsoft Corporation").Number("NoRemove", 1)
                .Text("DisplayIcon", location + @"\130.0.1\Installer\setup.exe,0");
        }

        Add("Microsoft Edge", "Microsoft Edge", EdgeDir, $"\"{EdgeSetup}\" --uninstall --system-level");
        Add("Microsoft EdgeWebView", "Microsoft Edge WebView2 Runtime", WebViewDir, $"\"{WebViewDir}\\130.0.1\\Installer\\setup.exe\" --uninstall");
        Add("Microsoft Edge Update", "Microsoft Edge Update", EdgeUpdateDir, $"\"{EdgeUpdateDir}\\MicrosoftEdgeUpdate.exe\" /uninstall");
        _w.Fs.AddFile(EdgeSetup).AddFile(EdgeDir + @"\msedge.exe").AddFile(EdgeDir + @"\130.0.1\msedge.dll")
            .AddFile(WebViewDir + @"\130.0.1\Installer\setup.exe").AddFile(WebViewDir + @"\130.0.1\msedgewebview2.exe")
            .AddFile(EdgeUpdateDir + @"\MicrosoftEdgeUpdate.exe").AddFile(EdgeCoreDir + @"\130.0.1\msedge.exe");
        _w.Services.Add("edgeupdate", ServiceKind.OwnProcess, $"\"{EdgeUpdateDir}\\MicrosoftEdgeUpdate.exe\" /svc")
            .Add("edgeupdatem", ServiceKind.OwnProcess, $"\"{EdgeUpdateDir}\\MicrosoftEdgeUpdate.exe\" /medsvc");
        _w.Tasks.Add(@"\MicrosoftEdgeUpdateTaskMachineCore", new ScheduledTaskAction(TaskActionKind.Exec,
            $"\"{EdgeUpdateDir}\\MicrosoftEdgeUpdate.exe\"", "/c"));

        const string family = "Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe";
        const string fullName = "Microsoft.MicrosoftEdge.Stable_130.0.1.0_neutral__8wekyb3d8bbwe";
        _w.Packages.Entries =
        [
            new(new PackageInfo(fullName, "Microsoft.MicrosoftEdge.Stable", family, "CN=Microsoft Corporation", new Version(130, 0, 1, 0),
                PackageArchitecture.Neutral, PackageKind.Main, PackageSignature.Store, PackageHealth.Ok, "Microsoft Edge", "Microsoft Corporation",
                @"C:\Program Files\WindowsApps\" + fullName, null, null), fullName, null),
        ];
        _w.Runner.OnRun = (_, _) => 93;
    }

    private static List<Finding> Listed(PhaseOneResult result) =>
        [.. (result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished?.Code}")).All];

    private static Finding? Record(PhaseOneResult result) =>
        Listed(result).SingleOrDefault(f => f.Target is RegistryKeyTarget key && key.Key.PhysicalSubKey.EndsWith(@"\Microsoft Edge", StringComparison.OrdinalIgnoreCase));

    private bool EdgeKeyExists() => _w.Registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry64, EdgeKey);

    private async Task AssertEdgeServicesAndTaskUntouched()
    {
        var services = await _w.Services.GetServicesAsync(Ct);
        Assert.Contains(services, l => (l.ToString() ?? "").Contains("edgeupdatem", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(await _w.Tasks.GetTaskAsync(@"\MicrosoftEdgeUpdateTaskMachineCore", Ct));
    }

    private void AssertEdgeNeighboursUntouched()
    {
        foreach (var folder in new[] { WebViewDir, EdgeUpdateDir, EdgeCoreDir })
        {
            Assert.Empty(_w.Q.MutationsUnder(folder));
        }

        Assert.True(_w.Fs.Exists(WebViewDir + @"\130.0.1\msedgewebview2.exe"));
        Assert.True(_w.Fs.Exists(EdgeUpdateDir + @"\MicrosoftEdgeUpdate.exe"));
    }

    [Fact]
    public async Task AC6_AC7_Code93_TheApplicationFolderGoesWithoutASelection_AndTheRecordIsOfferedTicked()
    {
        AddEdgeWorld();

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        Assert.False(_w.Fs.Exists(EdgeDir + @"\msedge.exe"));
        Assert.False(_w.Fs.Exists(EdgeDir)); // AC-6: the folder went whole
        Assert.True(EdgeKeyExists()); // FR-10: never by itself
        await AssertEdgeServicesAndTaskUntouched();
        var record = Record(result)!;
        Assert.True(record.IsSelectable);
        Assert.True(record.IsSelectedByDefault);
        Assert.DoesNotContain(Listed(result), f => f.IsSelectable
            && (Describe(f).Contains("EdgeWebView", StringComparison.OrdinalIgnoreCase) || Describe(f).Contains("EdgeUpdate", StringComparison.OrdinalIgnoreCase)
                || Describe(f).Contains("EdgeCore", StringComparison.OrdinalIgnoreCase) || Describe(f).Contains("edgeupdate", StringComparison.OrdinalIgnoreCase)));
        await _w.Interaction.DidNotReceive().AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());

        var summary = (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.False(EdgeKeyExists());
        var refusal = summary.Refusal!;
        Assert.Equal(93, refusal.ExitCode);
        Assert.True(refusal.FilesRemoved);
        Assert.True(refusal.EntryRemoved);
        Assert.False(refusal.NothingRemovable);
        Assert.Contains(refusal.Removal!.Items, i => i.Status == RemovalStatus.Quarantined);
        Assert.Equal("93", _w.Journal.Entries.Last(e => e.Kind == Core.Journal.JournalActionKind.WorkflowFinished).Data["refusal"]);
        AssertEdgeNeighboursUntouched();
        await AssertEdgeServicesAndTaskUntouched();
    }

    [Fact]
    public async Task AC8_AForeignProgramInsideTheFolder_NothingGoesByItself_AndTheRecordStays()
    {
        AddEdgeWorld();
        UninstallKeyBuilder.Machine64(_w.Registry, "WebApp").Program("Contoso Mail", $"\"{EdgeDir}\\Contoso\\unins000.exe\"")
            .Text("InstallLocation", EdgeDir + @"\Contoso");
        _w.Fs.AddFile(EdgeDir + @"\Contoso\unins000.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
        Assert.DoesNotContain(Record(result)!.Children.Prepend(Record(result)!), f => f.IsSelectable);
        var summary = (await session.DeclineAsync())!;
        Assert.Null(summary.Refusal!.Removal);
        Assert.True(summary.Refusal.NothingRemovable);
        Assert.Equal("Contoso Mail", summary.Refusal.HeldBy);
        Assert.False(summary.Refusal.FilesRemoved);
    }

    [Fact]
    public async Task AC9_ABusyFile_TheRestIsQuarantined_TheRecordIsNotSelectable()
    {
        AddEdgeWorld();
        _w.Fs.MarkBusy(EdgeDir + @"\msedge.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.True(_w.Fs.Exists(EdgeDir + @"\msedge.exe"));
        Assert.False(_w.Fs.Exists(EdgeDir + @"\130.0.1\msedge.dll"));
        // what is still on disk can be chosen again
        Assert.True(Listed(result).Single(f => Describe(f).EndsWith(@"Edge\Application", StringComparison.OrdinalIgnoreCase)).IsSelectable);
        var record = Record(result)!;
        Assert.False(record.IsSelectable);
        Assert.Equal(SkipReasonKind.ProgramFilesRemain, record.SkipReason!.Kind);
        // chosen again once the file is free
        _w.Fs.ReleaseBusy(EdgeDir + @"\msedge.exe");
        var summary = (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Summary!;
        Assert.False(_w.Fs.Exists(EdgeDir + @"\msedge.exe"));
        Assert.Contains(summary.Removal!.Items, i => i.Status == RemovalStatus.Quarantined);
        Assert.True(EdgeKeyExists());
    }

    [Fact]
    public async Task FR10_TheFolderCameBackAfterTheList_TheRecordIsNotRemoved()
    {
        AddEdgeWorld();
        var (session, result) = await _w.RunAsync("Microsoft Edge");
        var chosen = result.Scan!.DefaultSelection;
        _w.Fs.AddFile(EdgeDir + @"\msedge.exe");

        var summary = (await session.ExecuteAsync(chosen, Ct)).Summary!;

        Assert.True(EdgeKeyExists());
        Assert.Contains(summary.Removal!.Items, i => i.Status == RemovalStatus.Skipped && i.ReasonCode == "ProgramFilesRemain");
        Assert.False(summary.Refusal!.FilesRemoved);
    }

    [Fact]
    public async Task AC7_WithoutARefusal_TheTwoNarrowRulesDoNotAct()
    {
        AddEdgeWorld();
        _w.Runner.OnRun = (_, _) => 21; // the user cancelled: the question, as before
        _w.Answers.Enqueue(UninstallerResultAnswer.SearchLeftovers);

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        await _w.Interaction.Received(1).AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.True(_w.Fs.Exists(EdgeDir + @"\msedge.exe"));
        Assert.False(Record(result)!.IsSelectable); // S-06 by the name of the Store package, as before
        Assert.DoesNotContain(Listed(result), f => f.Target is FileSystemTarget && f.IsSelectedByDefault);
        // the skip of the folder above is inherited as before
        Assert.NotNull(Listed(result).Single(f => Describe(f).EndsWith(@"Edge\Application", StringComparison.OrdinalIgnoreCase)).SkipReason);
        var summary = (await session.DeclineAsync())!;
        Assert.Null(summary.Refusal);
    }

    [Fact]
    public async Task AC10_CancelInTheProcessQuestion_NothingIsRemoved()
    {
        AddEdgeWorld();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.Processes.Snapshot = new(1, 1, "user", [new ProcessInstance(10, 100, 1, "user", EdgeDir + @"\msedge.exe")]);
            return 93;
        };
        _w.Processes.OnTerminate = (_, _, _) => CloseResult.Refused;
        _w.Interaction.AskAsync(Arg.Any<UninstallQuestion<ProcessAnswer>>(), Arg.Any<CancellationToken>()).Returns(ProcessAnswer.Cancel);

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        Assert.True(result.Finished is not null, string.Join(", ", _w.Journal.Entries.Where(e => e.Kind == Core.Journal.JournalActionKind.ProcessClose).Select(e => e.Data["reason"])));
        Assert.Equal(WorkflowEnd.StoppedByStep, result.Finished!.End);
        Assert.Null(result.Finished.Refusal!.Removal);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task AC10_TheProgramChangedAfterTheRefusal_TheQuestionIsAsked()
    {
        AddEdgeWorld();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, EdgeKey, "DisplayVersion", RegistryValue.String("131"));
            return 93;
        };

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        await _w.Interaction.Received(1).AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.Equal(WorkflowEnd.FinishedByUser, result.Finished!.End);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task AC10_NoFreshIndexAfterTheRefusal_NothingIsRemoved()
    {
        AddEdgeWorld();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.FailIndex = true;
            return 93;
        };

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Equal(WorkflowEnd.Failed, result.Finished!.End);
        Assert.Equal("IndexBuildFailed", result.Finished.Code);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task AC10_AForeignProgramAppearsBetweenTheSearchAndTheRemoval_TheFolderStays()
    {
        AddEdgeWorld();
        _w.OnScan = () =>
        {
            _w.OnScan = null;
            _w.AddProgram("WebApp", "Contoso Mail", EdgeDir + @"\Contoso", $"\"{EdgeDir}\\Contoso\\unins000.exe\"");
            _w.Fs.AddFile(EdgeDir + @"\Contoso\unins000.exe");
        };

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
        var summary = (await session.DeclineAsync())!;
        Assert.True(summary.Refusal!.NothingRemovable);
        Assert.Equal("Contoso Mail", summary.Refusal.HeldBy);
    }

    [Fact]
    public async Task AC11_ASystemComponentWithTheSameCode_IsNotRemovedByItself()
    {
        AddEdgeWorld();
        _w.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, EdgeKey, "SystemComponent", RegistryValue.DWord(1));

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Null(result.Finished?.Refusal);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task AC11_ABatchRun_IsNotFollowedByARemoval()
    {
        AddEdgeWorld();
        await _w.Catalog.LoadAsync(Ct);
        var snapshot = _w.Catalog.Current;
        var program = snapshot.Programs.Single(p => p.DisplayName == "Microsoft Edge" && p.SourceId == RegistryProgramSource.SourceId);
        var session = _w.Workflow.TryStart(new UninstallRequest(program, snapshot, _w.Interaction, Batch: new BatchScope(Guid.NewGuid(), 2)))!;

        await session.RunUntilScanAsync(Ct);

        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("unconfirmed")]
    [InlineData("missing")]
    [InlineData("unknown")]
    public async Task AC8_ASharedUnconfirmedOrUnknownFolder_NothingGoesByItself(string kind)
    {
        const string home = @"C:\Program Files\Stuff";
        if (kind == "unknown")
        {
            // No InstallLocation, and the folder of the uninstaller is protected: no install folder at all.
            UninstallKeyBuilder.Machine64(_w.Registry, "Zephyr").Program("Zephyr", @"""C:\Program Files\unins000.exe""");
            _w.Fs.AddFile(@"C:\Program Files\unins000.exe");
        }
        else
        {
            _w.AddProgram("Zephyr", "Zephyr", home, @"""C:\Tools\zz\unins000.exe""");
        }

        if (kind is "shared" or "unconfirmed")
        {
            _w.Fs.AddFile(home + @"\data.bin");
        }

        if (kind == "shared")
        {
            _w.AddProgram("Other", "Other Tool", home, @"""C:\Tools\other\unins000.exe""");
        }

        _w.Fs.AddFile(@"C:\Tools\zz\unins000.exe").AddFile(@"C:\Tools\other\unins000.exe");
        _w.Runner.FailStart = true;

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.Empty(_w.Q.MutationsUnder(home));
        Assert.Empty(_w.Q.MutationsUnder(@"C:\Tools"));
        Assert.DoesNotContain(Listed(result), f => f.Target is RegistryKeyTarget key
            && key.Key.PhysicalSubKey.EndsWith(@"\Zephyr", StringComparison.OrdinalIgnoreCase) && f.IsSelectable);
        var summary = (await session.DeclineAsync())!;
        Assert.Null(summary.Refusal!.Removal);
        Assert.False(summary.Refusal.FilesRemoved);
    }

    [Fact]
    public async Task AfterARefusal_ASkipAboveByAPathOfAForeignProgram_IsStillInherited()
    {
        AddEdgeWorld();
        _w.AddProgram("Contoso", "Contoso Mail", @"C:\Program Files\Contoso", @"""C:\Program Files\Contoso\unins000.exe""");
        _w.Fs.AddFile(@"C:\Program Files\Contoso\unins000.exe");
        _w.ProposedReference = (MicrosoftDir + @"\Edge", @"C:\Program Files\Contoso\unins000.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
        var summary = (await session.DeclineAsync())!;
        Assert.True(summary.Refusal!.NothingRemovable);
    }

    [Fact]
    public async Task AC12_WithoutQuarantine_AFolderThatIsNotTheRememberedOne_StaysInTheQuarantine()
    {
        const string home = @"C:\Program Files\Zephyr";
        _w.Q.Settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\ProgramData\Uninstaller\Quarantine", UseFileQuarantine = false });
        _w.AddProgram("Zephyr", "Zephyr", home, $"\"{home}\\unins000.exe\"");
        _w.Fs.AddFile(home + @"\unins000.exe").AddFile(home + @"\Zephyr.exe");
        _w.Runner.FailStart = true;
        var scanned = false;
        _w.OnScan = () => scanned = true;
        _w.OnIndex = () =>
        {
            if (scanned)
            {
                _w.OnIndex = null;
                _w.DeleteTree(home);
                _w.Fs.AddFile(home + @"\new.dat");
            }
        };

        var (session, _) = await _w.RunAsync("Zephyr");

        var summary = (await session.DeclineAsync())!;
        Assert.DoesNotContain(summary.Refusal!.Removal!.Items, i => i.Status == RemovalStatus.DeletedPermanently);
        Assert.True(summary.Refusal.Removal.KeptInQuarantine > 0);
    }

    [Fact]
    public async Task AC12_SavesInsideTheFolder_StayAndAreListed()
    {
        const string home = @"C:\Program Files\Zephyr";
        _w.AddProgram("Zephyr", "Zephyr", home, $"\"{home}\\unins000.exe\"");
        _w.Fs.AddFile(home + @"\unins000.exe").AddFile(home + @"\Zephyr.exe").AddFile(home + @"\Profiles\slot1.sav");
        _w.ProposedSave = home + @"\Profiles";
        _w.Runner.FailStart = true;

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.True(_w.Fs.Exists(home + @"\Profiles\slot1.sav"));
        Assert.False(_w.Fs.Exists(home + @"\Zephyr.exe"));
        Assert.Contains(Listed(result), f => f.Group == FindingGroup.Saves && Describe(f).EndsWith("Profiles", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Listed(result), f => Describe(f).EndsWith(@"\Zephyr", StringComparison.OrdinalIgnoreCase) && f.Target is FileSystemTarget);
        var summary = (await session.DeclineAsync())!;
        Assert.True(summary.Refusal!.FilesRemoved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC17_UnplacedNamesakeAtScanOrRecheck_LeavesTheWholeFolderForReview(bool late)
    {
        const string home = @"C:\Program Files\ZphApp";
        const string product = "{11111111-2222-3333-4444-555555555555}";
        AddCrashing(home);
        _w.Fs.AddFile(home + @"\lib.dll");
        void AddNamesake() => UninstallKeyBuilder.Machine64(_w.Registry, product)
            .Program("Zephyr", "MsiExec.exe /X" + product).Number("WindowsInstaller", 1);

        if (late)
        {
            _w.OnScan = AddNamesake;
        }
        else
        {
            AddNamesake();
        }

        var snapshot = await LoadAsync();
        var old = snapshot.Programs.Single(p => p.DisplayName == "Zephyr" && p.Data.InstallLocation is not null);
        var session = _w.Workflow.TryStart(new UninstallRequest(old, snapshot, _w.Interaction, _w.Events))!;
        var result = await session.RunUntilScanAsync(Ct);

        Assert.Empty(_w.Q.MutationsUnder(home));
        Assert.True(_w.Fs.Exists(home + @"\lib.dll"));
        Assert.Contains(Listed(result), f => f.Target is FileSystemTarget file && file.Path.Value == home);
        var refusal = (await session.DeclineAsync())!.Refusal!;
        Assert.Null(refusal.Removal);
        Assert.True(refusal.NothingRemovable);
        Assert.Equal("Zephyr", refusal.HeldBy);
    }

    private const int Crash = unchecked((int)0xC0000005);

    private const string Zephyr = @"C:\Program Files\Zephyr";

    private void AddCrashing(string home = Zephyr, string? uninstall = null)
    {
        _w.AddProgram("Zephyr", "Zephyr", home, uninstall ?? $"\"{home}\\unins000.exe\"");
        _w.Fs.AddFile(home + @"\unins000.exe").AddFile(home + @"\Zephyr.exe");
        _w.Runner.OnRun = (_, _) => Crash;
    }

    private async Task AssertAsked(string folder, PhaseOneResult result)
    {
        await _w.Interaction.Received(1).AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.Null(result.Finished!.Refusal);
        Assert.Empty(_w.Q.MutationsUnder(folder));
    }

    private sealed class OnEvent(Action<WorkflowEvent> report) : IProgress<WorkflowEvent>
    {
        public void Report(WorkflowEvent value) => report(value);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("index")]
    [InlineData("beforeRemoval")]
    [InlineData("endOfWaiting")]
    public async Task AC10_StopAnywhereBetweenTheUninstallerAndTheRemoval_NothingIsRemoved(string moment)
    {
        AddEdgeWorld();
        UninstallSession? session = null;
        var finished = false;
        void Stop()
        {
            if (finished)
            {
                finished = false;
                session!.CancelCurrentStep();
            }
        }

        _w.OnUninstallerFinished = () =>
        {
            finished = true;
            if (moment == "endOfWaiting")
            {
                Stop();
            }
        };
        _w.OnRefresh = moment == "refresh" ? Stop : null;
        _w.OnIndex = moment == "index" ? Stop : null;
        _w.Events = new OnEvent(e =>
        {
            if (moment == "beforeRemoval" && e is StepStateChanged { Step.Id: WorkflowStep.ScanId, State: StepState.Done })
            {
                Stop();
            }
        });

        session = await _w.StartAsync("Microsoft Edge");
        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished!.End);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task S1_4_ACrashWhileItsChildStillRuns_IsNotARefusal()
    {
        AddCrashing();
        _w.Runner.ChildrenOutlivedRoot = true;

        var (_, result) = await _w.RunAsync("Zephyr");

        await AssertAsked(Zephyr, result);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Acme\Hub\Hub.exe")]
    [InlineData(@"C:\Windows\System32\rundll32.exe")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    public async Task S1_5_ARunFileOfAnotherProgramOrOfWindows_IsNotARefusal(string exe)
    {
        _w.AddProgram("Hub", "Acme Hub", @"C:\Program Files\Acme\Hub", @"""C:\Program Files\Acme\Hub\unins000.exe""");
        _w.Fs.AddFile(@"C:\Program Files\Acme\Hub\unins000.exe").AddFile(exe);
        AddCrashing(uninstall: $"\"{exe}\" -uninstall=zephyr");

        var (_, result) = await _w.RunAsync("Zephyr");

        await AssertAsked(Zephyr, result);
    }

    [Fact]
    public async Task S1_6_TheVersionInstallerLayoutInAFolderNotCalledApplication_KeepsTheFolder()
    {
        const string home = @"C:\Work\Thesis";
        _w.AddProgram("Zephyr", "Zephyr", home, $"\"{home}\\2.1\\Installer\\setup.exe\"");
        _w.Fs.AddFile(home + @"\2.1\Installer\setup.exe").AddFile(home + @"\thesis.docx");
        _w.Runner.OnRun = (_, _) => 93;

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.Empty(_w.Q.MutationsUnder(home));
        Assert.True((await session.DeclineAsync())!.Refusal!.NothingRemovable);
    }

    [Fact]
    public async Task S1_7_ASkipAboveByTheExactNameOfAnotherProgram_IsStillInherited()
    {
        AddEdgeWorld();
        _w.AddProgram("JustEdge", "Edge", @"C:\Program Files\Elsewhere", @"""C:\Program Files\Elsewhere\unins000.exe""");
        _w.Fs.AddFile(@"C:\Program Files\Elsewhere\unins000.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
        var summary = (await session.DeclineAsync())!;
        Assert.True(summary.Refusal!.NothingRemovable);
        Assert.Equal("Edge", summary.Refusal.HeldBy);
    }

    [Theory]
    [InlineData("Acme Suite", false)]
    [InlineData("Acme Launcher", true)]
    public async Task S1_8_AForeignRootAbove_KeepsTheFolder_UnlessItIsALauncher(string outer, bool removed)
    {
        const string suite = @"C:\Program Files\Acme";
        const string home = suite + @"\Zephyr";
        _w.AddProgram("Outer", outer, suite, $"\"{suite}\\unins000.exe\"");
        _w.Fs.AddFile(suite + @"\unins000.exe");
        AddCrashing(home);

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.Equal(removed, !_w.Fs.Exists(home + @"\Zephyr.exe"));
        var summary = (await session.DeclineAsync())!;
        Assert.Equal(removed ? null : outer, summary.Refusal!.HeldBy);
    }

    [Theory]
    [InlineData("gog", true)]
    [InlineData("scoop", false)]
    [InlineData("chocolatey", false)]
    public async Task S1_8_AGameInTheLibraryOfALauncher_Goes_AProgramInTheFolderOfAPackageManager_Stays(string owner, bool removed)
    {
        const string library = @"C:\Games\Library";
        const string home = library + @"\Zephyr";
        _w.Library = (owner, library);
        AddCrashing(home);

        var (session, _) = await _w.RunAsync("Zephyr");

        Assert.Equal(removed, !_w.Fs.Exists(home + @"\Zephyr.exe"));
        Assert.Equal(!removed, (await session.DeclineAsync())!.Refusal!.NothingRemovable);
    }

    [Fact]
    public async Task R1_1_TheFolderOfTheMsiComponents_GoesAsTheInstallFolder()
    {
        _w.AddProgram("Zephyr", "Zephyr", "", @"""C:\Tools\zz\unins000.exe""");
        _w.Fs.AddFile(@"C:\Tools\zz\unins000.exe").AddFile(Zephyr + @"\Zephyr.exe");
        _w.ComponentFolder = ("Zephyr", Zephyr);
        _w.Runner.FailStart = true;

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.False(_w.Fs.Exists(Zephyr + @"\Zephyr.exe"));
        Assert.True((await session.DeclineAsync())!.Refusal!.FilesRemoved);
    }

    [Fact]
    public async Task R1_3_AnIncompleteSearch_IsNamedAsTheReason()
    {
        AddCrashing();
        _w.OnScan = () => throw new InvalidOperationException("provider");

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.Empty(_w.Q.MutationsUnder(Zephyr));
        var summary = (await session.DeclineAsync())!;
        Assert.True(summary.Refusal!.SearchIncomplete);
    }

    /// <summary>A program of its own with a crash code: the folder with saves found by the search.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AC12_AnUninstallerThatDoesNotStart_TheFolderGoes_WithOrWithoutQuarantine_AndNoQuestion(bool quarantine)
    {
        const string home = @"C:\Program Files\Zephyr";
        _w.Q.Settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\ProgramData\Uninstaller\Quarantine", UseFileQuarantine = quarantine });
        _w.AddProgram("Zephyr", "Zephyr", home, $"\"{home}\\unins000.exe\"");
        _w.Fs.AddFile(home + @"\unins000.exe").AddFile(home + @"\Zephyr.exe");
        _w.Runner.FailStart = true;

        var (session, result) = await _w.RunAsync("Zephyr");

        Assert.False(_w.Fs.Exists(home + @"\Zephyr.exe"));
        var summary = (await session.DeclineAsync())!;
        Assert.Null(summary.Refusal!.ExitCode);
        Assert.Equal(quarantine ? RemovalStatus.Quarantined : RemovalStatus.DeletedPermanently,
            Assert.Single(summary.Refusal.Removal!.Items).Status);
        await _w.Interaction.DidNotReceive().AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
    }
}
