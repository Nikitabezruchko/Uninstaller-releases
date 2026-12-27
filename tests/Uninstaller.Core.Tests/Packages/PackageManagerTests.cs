using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Packages;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Launchers;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Packages;

/// <summary>F-091 over fakes (S-17): neither Scoop nor Chocolatey is ever started.</summary>
public sealed class PackageManagerTests : IDisposable
{
    private const string Scoop = @"C:\Users\alice\scoop";
    private const string Choco = @"C:\ProgramData\chocolatey";
    private const string Shell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
    private readonly AnchorWorld _world = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly CountingStarter _starter = new();
    private readonly MemoryJournal _journal = new();
    private readonly SteppedClock _time = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private FakeFileSystem Files => _world.Files;

    public void Dispose() => _world.Dispose();

    private ScoopTool ScoopTool() => new(Files, _world.System.Environment, new ListLogger<ScoopTool>());

    private ChocolateyTool ChocoTool() => new(Files, _world.System.Registry, _world.System.Environment, new ListLogger<ChocolateyTool>());

    private PackageUninstallMethod Method() =>
        new([ScoopTool(), ChocoTool()], _runner, _starter, _journal, _time, new ListLogger<PackageUninstallMethod>());

    private void AddFile(string path, string content = "x")
    {
        var parts = path.Split('\\');
        for (var i = 2; i < parts.Length; i++)
        {
            var folder = string.Join('\\', parts[..i]);
            if (!Files.Exists(folder))
            {
                Files.AddDirectory(folder);
            }
        }

        Files.AddFile(path, content);
    }

    private void AddScoop(string root = Scoop, params string[] apps)
    {
        AddFile(Shell);
        AddFile($@"{root}\apps\scoop\current\bin\scoop.ps1");
        foreach (var app in apps)
        {
            AddFile($@"{root}\apps\{app}\current\manifest.json", """{ "version": "2.1", "homepage": "https://example.org" }""");
        }
    }

    private void AddChoco()
    {
        AddFile($@"{Choco}\choco.exe");
        AddFile($@"{Choco}\helpers\functions.psm1");
        Files.AddDirectory($@"{Choco}\lib");
    }

    private void AddPackage(string id, string? dependsOn = null)
    {
        var dependency = dependsOn is null ? "" : $"""<dependencies><dependency id="{dependsOn}" /></dependencies>""";
        AddFile($@"{Choco}\lib\{id}\{id}.nuspec",
            $"""<package xmlns="http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd"><metadata><id>{id}</id><version>1.0</version><title>{id} title</title>{dependency}</metadata></package>""");
        AddFile($@"{Choco}\lib\{id}\tools\chocolateyUninstall.ps1");
    }

    private void CloseChoco()
    {
        var entries = Files.EnumerateRecursive(Choco).ToList();
        foreach (var folder in entries.Where(e => e.IsDirectory).Select(e => e.Path).Prepend(Choco))
        {
            Files.SetProtected(folder, grantUsersRead: true);
        }

        foreach (var file in entries.Where(e => !e.IsDirectory))
        {
            Files.SetOwner(file.Path, FakeFileSystem.AdministratorsSid);
        }
    }

    private async Task<CatalogSnapshot> LoadAsync()
    {
        var environment = _world.System.Environment;
        IPackageTool[] tools = [ScoopTool(), ChocoTool()];
        var sources = new List<IProgramSource>
        {
            new RegistryProgramSource(new RegistryUninstallReader(_world.System.Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>())),
        };
        sources.AddRange(tools.Select(t => new PackageProgramSource(t, new ListLogger<PackageProgramSource>())));
        var paths = new InstallPathChecker(_world.Normalizer, environment, Files, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog(sources, [], [new BuiltInProgramClassifier(), new LauncherClassifier()], paths, TestClock.Create(), new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(_ct);
        _world.Contributors.Clear();
        _world.Contributors.Add(new PackageAnchorContributor(tools));
        foreach (var program in catalog.Current.Programs)
        {
            _world.Replace(program);
        }

        return catalog.Current;
    }

    private static string[] Shown(CatalogSnapshot snapshot) =>
        [.. snapshot.Programs.Where(p => (p.Traits & ProgramTraits.Hidden) == 0).Select(p => p.Id.Value)];

    [Fact]
    public async Task NoManagers_NothingIsAdded()
    {
        var snapshot = await LoadAsync();

        Assert.Empty(snapshot.Programs);
        Assert.All(snapshot.Sources.Values, s => Assert.Equal(SourceState.Loaded, s.State));
    }

    [Fact]
    public async Task Scoop_AppsAreListed_ScoopItselfIsNot()
    {
        AddScoop(Scoop, "git", "7zip");

        var snapshot = await LoadAsync();

        Assert.Equal(["scoop:7zip", "scoop:git"], Shown(snapshot));
        var git = snapshot.Find(new ProgramId("scoop:git"))!;
        Assert.Equal(("git", "2.1", $@"{Scoop}\apps\git", InstallerType.Scoop),
            (git.DisplayName, git.Data.Version, git.Data.InstallLocation!.Value.Value, git.Data.InstallerType));
    }

    [Theory]
    [InlineData("variable")]
    [InlineData("config")]
    public async Task Scoop_AnotherRoot_FromTheVariableOrTheConfig(string from)
    {
        AddScoop(@"D:\Tools\scoop", "git");
        if (from == "variable")
        {
            _world.System.Environment.SetVariable("SCOOP", @"D:\Tools\scoop\");
        }
        else
        {
            AddFile(@"C:\Users\alice\.config\scoop\config.json", """{ "root_path": "D:\\Tools\\scoop" }""");
        }

        Assert.Equal(["scoop:git"], Shown(await LoadAsync()));
    }

    [Theory]
    [InlineData(@"apps\7zip\current\7z.exe")]
    [InlineData(@"shims\7z.exe")]
    [InlineData(@"persist\git\config")]
    [InlineData(@"buckets\main\git.json")]
    public async Task Scoop_RemovingOneApp_NeverTouchesTheRestOfScoop_S05(string other)
    {
        AddScoop(Scoop, "git", "7zip");
        await LoadAsync();
        var index = await _world.IndexAsync(await _world.CaptureAsync("scoop:git"));
        var context = new SafetyContext { Index = index };

        VerdictAssert.Rejected(_world.Guard.Evaluate(_world.File($@"{Scoop}\{other}"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(_world.Guard.Evaluate(_world.Folder($@"{Scoop}\apps"), context), SafetyRuleId.S05);
        Assert.True(_world.Guard.Evaluate(_world.File($@"{Scoop}\apps\git\2.1\left.txt"), context).IsAllowed);
    }

    [Fact]
    public async Task Scoop_IsStartedWithoutElevation_AndThePresenceDecides()
    {
        AddScoop(Scoop, "git");
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;

        var run = Method().RunAsync(git, null, _ct);
        await _time.DriveAsync(run, second =>
        {
            if (second == 3)
            {
                RemoveFolder($@"{Scoop}\apps\git");
            }
        }, _ct);

        var result = await run;
        Assert.Equal((NativeOutcome.Removed, true), (result.Outcome, result.EntryGone));
        Assert.Equal([(Shell, $@"-NoProfile -ExecutionPolicy Bypass -File ""{Scoop}\apps\scoop\current\bin\scoop.ps1"" uninstall git")], _starter.Started);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task Scoop_StillThereAfterFiveMinutes_IsNotConfirmed()
    {
        AddScoop(Scoop, "git");
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;

        var run = Method().RunAsync(git, null, _ct);
        await _time.DriveAsync(run, null, _ct);

        Assert.Equal(NativeOutcome.Unconfirmed, (await run).Outcome);
    }

    [Fact]
    public async Task Scoop_AppForAllUsers_IsShownButNotRemoved()
    {
        AddScoop(Scoop, "git");
        AddFile(@"C:\ProgramData\scoop\apps\git\current\manifest.json", """{ "version": "2.1" }""");
        var snapshot = await LoadAsync();
        Assert.Equal(["scoop:git", "scoop:global.git"], Shown(snapshot));

        var result = await Method().RunAsync(snapshot.Find(new ProgramId("scoop:global.git"))!, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.PackageForAllUsers), (result.Outcome, result.Reason));
        Assert.Empty(_starter.Started);
    }

    [Theory]
    [InlineData(UnelevatedStartState.NeedsUnelevated)]
    [InlineData(UnelevatedStartState.StartFailed)]
    public async Task Scoop_CannotBeStartedWithoutElevation_IsNeverStartedElevated(UnelevatedStartState state)
    {
        AddScoop(Scoop, "git");
        _starter.Answer = new(state, 5);
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;

        var result = await Method().RunAsync(git, null, _ct);

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.PackageToolNotStarted), (result.Outcome, result.Reason));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task JournalUnavailable_NothingIsStarted_S18()
    {
        AddScoop(Scoop, "git");
        _journal.Fails = true;
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;

        Assert.Equal(NativeReason.JournalUnavailable, (await Method().RunAsync(git, null, _ct)).Reason);
        Assert.Empty(_starter.Started);
    }

    /// <summary>Without the manager the folder must not be deleted behind its back: neither here nor by a forced removal.</summary>
    [Theory]
    [InlineData("scoop")]
    [InlineData("chocolatey")]
    public async Task ManagerIsMissingOrUnsafe_NoOtherMethodAnswers_AndTheForcedRemovalIsRefused(string tool)
    {
        AddScoop(Scoop, "git");
        AddChoco();
        AddPackage("jq");
        var snapshot = await LoadAsync();
        var program = snapshot.Find(new ProgramId(tool == "scoop" ? "scoop:git" : "chocolatey:jq"))!;
        RemoveFolder($@"{Scoop}\apps\scoop"); // Chocolatey: its folder is open for ordinary users
        var chain = new UninstallerCheckChain([Method(), new NoCommandMethod()]);

        var check = await chain.CheckAsync(program, _ct);
        var assessment = await new ForcedUninstallGuard(chain).AssessAsync(program, snapshot, _ct);

        Assert.Equal(tool == "scoop" ? NativeReason.PackageToolNotFound : NativeReason.PackageToolUnsafe, check.Reason);
        Assert.False(check.IsProvenAbsent);
        Assert.Equal(ForcedRefusal.Unclear, assessment.Refusal);
    }

    [Fact]
    public async Task Forced_PackageWithAProvenAbsentAnswer_IsStillRefused()
    {
        AddScoop(Scoop, "git");
        var snapshot = await LoadAsync();

        var assessment = await new ForcedUninstallGuard(new NoCommandMethod()).AssessAsync(snapshot.Find(new ProgramId("scoop:git"))!, snapshot, _ct);

        Assert.Equal(ForcedRefusal.Unclear, assessment.Refusal);
    }

    [Fact]
    public async Task Chocolatey_HelpersNeededPackagesAndLiveEntriesAreNotListed()
    {
        AddChoco();
        AddPackage("jq");
        AddPackage("chocolatey");
        AddPackage("chocolatey-core.extension");
        AddPackage("git", dependsOn: "git.install");
        AddPackage("git.install");
        AddPackage("app", dependsOn: "runtime");
        AddPackage("runtime");
        AddPackage("vlc", dependsOn: "vlc.install");
        AddPackage("vlc.install");
        AddSnapshot("vlc.install", "VLC media player");
        AddSnapshot("jq", "Gone");
        UninstallKeyBuilder.Machine64(_world.System.Registry, "VLC media player").Program("VLC");

        Assert.Equal(["chocolatey:app", "chocolatey:git", "chocolatey:jq", "reg:HKLM:64:VLC media player"], Shown(await LoadAsync()));
    }

    [Fact]
    public async Task Chocolatey_ClosedFolder_RunsChocoForThePackageAndItsPart()
    {
        AddChoco();
        AddPackage("git", dependsOn: "git.portable");
        AddPackage("git.portable");
        CloseChoco();
        var git = (await LoadAsync()).Find(new ProgramId("chocolatey:git"))!;
        _runner.OnRun = (_, _) =>
        {
            RemoveFolder($@"{Choco}\lib\git");
            RemoveFolder($@"{Choco}\lib\git.portable");
            return 3010;
        };

        var result = await Method().RunAsync(git, null, _ct);

        Assert.Equal(NativeOutcome.RemovedRebootRequired, result.Outcome);
        Assert.Equal([($@"{Choco}\choco.exe", "uninstall git git.portable -y --no-progress")], _runner.Calls);
    }

    [Theory]
    [InlineData(0, NativeOutcome.Unconfirmed)]
    [InlineData(1, NativeOutcome.Error)]
    public async Task Chocolatey_PackageIsStillThere_IsNeverRemoved(int code, NativeOutcome expected)
    {
        AddChoco();
        AddPackage("jq");
        CloseChoco();
        _runner.OnRun = (_, _) => code;

        Assert.Equal(expected, (await Method().RunAsync((await LoadAsync()).Find(new ProgramId("chocolatey:jq"))!, null, _ct)).Outcome);
    }

    [Theory]
    [InlineData(@"C:\ProgramData\chocolatey")]
    [InlineData(@"C:\ProgramData\chocolatey\choco.exe")]
    [InlineData(@"C:\ProgramData\chocolatey\helpers\functions.psm1")]
    [InlineData(@"C:\ProgramData\chocolatey\lib")]
    [InlineData(@"C:\ProgramData\chocolatey\.chocolatey\jq.1.0\.registry")]
    [InlineData(@"C:\ProgramData\chocolatey\tools\7z.exe")]
    [InlineData(@"C:\ProgramData\chocolatey\choco.exe.config")]
    [InlineData(@"C:\ProgramData\chocolatey\lib\jq\tools\chocolateyUninstall.ps1")]
    public async Task Chocolatey_AnythingOrdinaryUsersCanChange_IsNotStartedElevated(string open)
    {
        AddChoco();
        AddPackage("jq");
        AddSnapshot("jq", "Gone");
        AddFile($@"{Choco}\tools\7z.exe");
        AddFile($@"{Choco}\choco.exe.config");
        CloseChoco();
        Files.GrantUsersWrite(open);

        var result = await Method().RunAsync((await LoadAsync()).Find(new ProgramId("chocolatey:jq"))!, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.PackageToolUnsafe), (result.Outcome, result.Reason));
        Assert.Empty(_runner.Calls);
    }

    /// <summary>S1-2: a disconnected drive and an unreadable config are not a proof that the app is gone.</summary>
    [Theory]
    [InlineData("folder")]
    [InlineData("config")]
    public async Task Scoop_RootIsGoneOrUnknown_IsNeverRemoved(string what)
    {
        AddScoop(@"D:\Tools\scoop", "git");
        AddFile(@"C:\Users\alice\.config\scoop\config.json", """{ "root_path": "D:\\Tools\\scoop" }""");
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;
        if (what == "folder")
        {
            RemoveFolder(@"D:\Tools");
        }
        else
        {
            RemoveFolder(@"C:\Users\alice\.config\scoop\config.json");
            AddFile(@"C:\Users\alice\.config\scoop\config.json", "{ broken");
        }

        var result = await Method().RunAsync(git, null, _ct);

        Assert.Equal(NativeOutcome.NotFound, result.Outcome);
        Assert.NotEqual(true, result.EntryGone);
        Assert.NotEqual(NativeOutcome.Removed, (await Method().RecheckAsync(result, _ct)).Outcome);
        Assert.Empty(_starter.Started);
    }

    /// <summary>The same app of the same version in another Scoop is not the one that was shown.</summary>
    [Fact]
    public async Task Scoop_AnotherRootSinceTheList_NothingIsStarted()
    {
        AddScoop(Scoop, "git");
        AddScoop(@"D:\Tools\scoop", "git");
        var git = (await LoadAsync()).Find(new ProgramId("scoop:git"))!;
        _world.System.Environment.SetVariable("SCOOP", @"D:\Tools\scoop");

        Assert.NotEqual(NativeOutcome.Removed, (await Method().RunAsync(git, null, _ct)).Outcome);
        Assert.Empty(_starter.Started);
    }

    /// <summary>S-05: a config that broke later does not take the protection away; one never read is an error.</summary>
    [Fact]
    public async Task ForeignRoots_ConfigBreaksLater_TheKnownOnesStay()
    {
        AddScoop(Scoop, "git");
        AddChoco();
        AddPackage("7zip");
        var snapshot = await LoadAsync();
        var contributor = new PackageAnchorContributor([ScoopTool(), ChocoTool()]);
        var before = contributor.ContributeForeignRoots(snapshot);
        AddFile(@"C:\Users\alice\.config\scoop\config.json", "{ broken");

        Assert.NotEmpty(before);
        Assert.Equal(before, contributor.ContributeForeignRoots(snapshot));
        Assert.Throws<SystemIoException>(() => new PackageAnchorContributor([ScoopTool(), ChocoTool()]).ContributeForeignRoots(snapshot));
    }

    [Fact]
    public async Task Scoop_UnreadableConfig_FailsTheSource()
    {
        AddScoop(Scoop, "git");
        AddFile(@"C:\Users\alice\.config\scoop\config.json", "{ broken");

        Assert.Equal(SourceState.Failed, (await LoadAsync()).Sources["scoop"].State);
    }

    [Fact]
    public async Task Scoop_VariableThatCannotBeUsed_IsNotReplacedByTheDefaultFolder()
    {
        AddScoop(Scoop, "git");
        _world.System.Environment.SetVariable("SCOOP", @"\\server\scoop");

        Assert.Empty(Shown(await LoadAsync()));
    }

    /// <summary>R1-1: "git" is gone, "git.install" with the program itself is not.</summary>
    [Fact]
    public async Task Chocolatey_PartOfThePairIsLeft_IsNotRemoved()
    {
        AddChoco();
        AddPackage("git", dependsOn: "git.install");
        AddPackage("git.install");
        CloseChoco();
        var git = (await LoadAsync()).Find(new ProgramId("chocolatey:git"))!;
        _runner.OnRun = (_, _) =>
        {
            RemoveFolder($@"{Choco}\lib\git");
            return 1;
        };

        Assert.Equal(NativeOutcome.Error, (await Method().RunAsync(git, null, _ct)).Outcome);
    }

    /// <summary>S-15: a runtime is named by the id of its package.</summary>
    [Theory]
    [InlineData("vcredist2022", true)]
    [InlineData("dotnet-sdk", true)]
    [InlineData("windowsdesktop-runtime", true)]
    [InlineData("7zip", false)]
    public async Task Runtimes_HaveNoLeftoverSearch_S15(string app, bool system)
    {
        AddScoop(Scoop, app);
        AddFile($@"C:\ProgramData\scoop\apps\{app}\current\manifest.json", "{}");
        AddChoco();
        AddPackage(app);
        var snapshot = await LoadAsync();

        Assert.All(new[] { "scoop:", "scoop:global.", "chocolatey:" }, prefix =>
            Assert.Equal(system, snapshot.Find(new ProgramId(prefix + app))!.Traits.HasFlag(ProgramTraits.NoLeftoverSearch)));
    }

    [Fact]
    public async Task Chocolatey_VariableNamesAnotherFolder_IsNotStarted()
    {
        AddChoco();
        AddPackage("jq");
        CloseChoco();
        _world.System.Environment.SetVariable("ChocolateyInstall", @"C:\Users\alice\choco");

        var result = await Method().RunAsync((await LoadAsync()).Find(new ProgramId("chocolatey:jq"))!, null, _ct);

        Assert.Equal(NativeReason.PackageToolUnsafe, result.Reason);
    }

    [Theory]
    [InlineData("git", true)]
    [InlineData("7zip", true)]
    [InlineData("chocolatey-core.extension", true)]
    [InlineData("-g", false)]
    [InlineData(".x", false)]
    [InlineData("a b", false)]
    [InlineData("a;b", false)]
    [InlineData("a\"b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void PackageId_OnlyPlainNames(string? id, bool valid) => Assert.Equal(valid, PackageId.IsValid(id));

    private void AddSnapshot(string id, string key) => AddFile($@"{Choco}\.chocolatey\{id}.1.0\.registry",
        $"""<?xml version="1.0" encoding="utf-8"?><registrySnapshot><user>S-1</user><keys><key displayName="x"><RegistryView>Default</RegistryView><KeyPath>HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{key}</KeyPath></key></keys></registrySnapshot>""");

    private void RemoveFolder(string path) => Files.RemoveByAnotherProcess(path);

    /// <summary>What the registry method says about a record without an Uninstall entry.</summary>
    private sealed class NoCommandMethod : INativeUninstallMethod, IUninstallerCheck
    {
        public Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct) => Task.FromResult(false);

        public Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct) =>
            Task.FromResult(new UninstallerCheck(null, NativeReason.MissingCommand));

        public Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct) => throw new NotSupportedException();

        public Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct) => throw new NotSupportedException();
    }
}
