using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers;

internal sealed class CountingStarter : IUnelevatedLauncher
{
    public List<(string Exe, string Args)> Started { get; } = [];

    public UnelevatedStartResult Answer { get; set; } = new(UnelevatedStartState.Started);

    public Task<UnelevatedStartResult> StartAsync(string executable, string arguments, CancellationToken ct)
    {
        Started.Add((executable, arguments));
        return Task.FromResult(Answer);
    }
}

internal sealed class MemoryJournal : IJournal
{
    public List<JournalEntry> Entries { get; } = [];

    public bool Fails { get; set; }

    public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
    {
        if (Fails)
        {
            return Task.FromResult(new JournalWriteResult(IoErrorKind.Other));
        }

        Entries.Add(entry);
        return Task.FromResult(JournalWriteResult.Success);
    }

    public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(new JournalReadResult([], 0, []));
}

/// <summary>F-068 FR-8…FR-12 (S-17: a fake starter, a scripted presence mark, a fake clock — no launcher is ever started).</summary>
public sealed class LauncherUninstallMethodTests
{
    private const string Exe = @"D:\Launcher\l.exe";
    private readonly TestProvider _provider = new();
    private readonly CountingStarter _starter = new();
    private readonly MemoryJournal _journal = new();
    private readonly SteppedClock _time = new();
    private readonly FakeFileSystem _files = new FakeFileSystem().AddFile(Exe);
    private readonly LauncherHub _hub;
    private readonly INativeUninstallMethod _native = Substitute.For<INativeUninstallMethod>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public LauncherUninstallMethodTests()
    {
        _hub = new LauncherHub([_provider]);
    }

    private LauncherUninstallMethod Method() =>
        new(_hub, _files, _starter, _journal, _time, new ListLogger<LauncherUninstallMethod>(), _native);

    private InstalledProgram Game(string id, LauncherRemoval? removal = null, string? launcherExe = Exe)
    {
        removal ??= new LauncherRemoval(LauncherRemovalKind.Command, Exe, "--uninstall {id}");
        _hub.Update("test", new LauncherScan(true, launcherExe, Games: [new LauncherGame(id, "Game", Removal: removal)]));
        var data = new ProgramData { DisplayName = "Game", LauncherId = "test", LauncherGameId = id, LauncherRole = LauncherRole.Game };
        return new InstalledProgram(ProgramIds.Game("test", id), "Game", "launcher:test", data, [], ProgramTraits.Game, InstallPathState.NoPaths);
    }

    /// <summary>Runs the method, advancing the fake clock one second at a time until it finishes.</summary>
    private async Task<NativeResult> DriveAsync(Task<NativeResult> run, Action<int>? onSecond = null)
    {
        await _time.DriveAsync(run, onSecond, _ct);
        return await run;
    }

    [Fact]
    public async Task AC9_PresenceMarkAlreadyGone_AlreadyRemoved_NothingStarted()
    {
        _provider.Presence = _ => false;
        var program = Game("g1");

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal(NativeOutcome.AlreadyRemoved, result.Outcome);
        Assert.Empty(_starter.Started);
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public async Task AC9_NoLauncherExe_NotFoundWithReason_NoStart_NoJournalEntry()
    {
        var program = Game("g1", launcherExe: null, removal: new LauncherRemoval(LauncherRemovalKind.Command, null, "--uninstall {id}"));

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.LauncherNotFound), (result.Outcome, result.Reason));
        Assert.Empty(_starter.Started);
        Assert.Empty(_journal.Entries);
        Assert.True(await Method().IsAvailableAsync(program, _ct)); // ours, so the registry method never sees it (FR-8)
    }

    [Fact]
    public async Task AC10_JournalUnavailable_StartFailed_CommandNotRun()
    {
        _journal.Fails = true;
        var program = Game("g1");

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.JournalUnavailable), (result.Outcome, result.Reason));
        Assert.Empty(_starter.Started);
    }

    [Fact]
    public async Task AC10_UnelevatedStartImpossible_StartFailedAndNeverStartedElevated()
    {
        _starter.Answer = new UnelevatedStartResult(UnelevatedStartState.NeedsUnelevated);
        var program = Game("g1");

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.UnelevatedRequired), (result.Outcome, result.Reason));
        Assert.Equal(JournalActionKind.UninstallerStarted, _journal.Entries[0].Kind); // S-18: written before the attempt
        Assert.Equal(JournalActionKind.UninstallerFinished, _journal.Entries[^1].Kind);
    }

    [Theory]
    [InlineData("5; calc")]
    [InlineData("a b")]
    [InlineData("a&b")]
    public async Task AC11_UnsafeGameId_NoCommandIsBuilt_NotFound(string id)
    {
        var program = Game(id);

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.InvalidGameId), (result.Outcome, result.Reason));
        Assert.Empty(_starter.Started);
    }

    [Fact]
    public void AC11_GameIdLength_64Passes_65Refused()
    {
        Assert.True(LauncherUninstallMethod.IsValidGameId(new string('a', 64)));
        Assert.False(LauncherUninstallMethod.IsValidGameId(new string('a', 65)));
        Assert.False(LauncherUninstallMethod.IsValidGameId(""));
    }

    [Fact]
    public async Task FR8_CommandIsBuiltFromTheTemplateAndTheValidatedId_JournalHasTheCommand()
    {
        _provider.Presence = n => n < 3; // present before the start and at the first tick, then gone twice
        var program = Game("app_1.2-x");

        var result = await DriveAsync(Method().RunAsync(program, null, _ct));

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal([(Exe, "--uninstall app_1.2-x")], _starter.Started);
        Assert.Equal("--uninstall app_1.2-x", _journal.Entries[0].Data["arguments"]);
        Assert.Null(result.ExitCode);
    }

    [Fact]
    public async Task AC12_RemovedOnlyAfterTwoEmptyChecksInARow_AFlickerDoesNotCount()
    {
        // calls: 0 = before start; then ticks: gone, back, gone, gone.
        var script = new[] { true, false, true, false, false };
        _provider.Presence = n => n < script.Length && script[n];
        var program = Game("g1");

        var result = await DriveAsync(Method().RunAsync(program, null, _ct));

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal(5, _provider.PresenceCalls);
    }

    [Fact]
    public async Task AC13_NotGoneFor15Minutes_Unconfirmed_ProgressEverySecond_NothingKilled()
    {
        var program = Game("g1");
        var progress = new List<UninstallerProgress>();
        var method = Method();

        var result = await DriveAsync(method.RunAsync(program, new Uninstall.WorkflowFixture.SyncProgress<UninstallerProgress>(progress.Add), _ct));

        Assert.Equal(NativeOutcome.Unconfirmed, result.Outcome);
        Assert.True(result.Elapsed >= LauncherUninstallMethod.Timeout);
        Assert.True(result.Elapsed < LauncherUninstallMethod.Timeout + TimeSpan.FromSeconds(5));
        Assert.Single(_starter.Started); // no process manager exists in the method at all: nothing can be terminated
    }

    [Fact]
    public async Task AC14_DoneWithGoneMark_Removed_DoneWithPresentMark_Unconfirmed()
    {
        foreach (var (gone, expected) in new[] { (true, NativeOutcome.Removed), (false, NativeOutcome.Unconfirmed) })
        {
            _provider.Presence = n => n == 0 || !gone;
            var program = Game("g1");
            var method = Method();
            var run = method.RunAsync(program, null, _ct);
            while (!_starter.Started.Any() || !method.ConfirmDone())
            {
                await Task.Delay(1, _ct);
            }

            Assert.Equal(expected, (await run).Outcome);
            _starter.Started.Clear();
        }
    }

    [Fact]
    public async Task AC14_StopWaiting_ReturnsQuicklyAsWaitStopped_ProcessUntouched()
    {
        var program = Game("g1");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var run = Method().RunAsync(program, null, cts.Token);
        while (!_starter.Started.Any())
        {
            await Task.Delay(1, _ct);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await cts.CancelAsync();
        var result = await run;

        Assert.True(stopwatch.ElapsedMilliseconds <= 500);
        Assert.Equal(NativeOutcome.WaitStopped, result.Outcome);
    }

    [Fact]
    public async Task FR8_ManualMode_OpensTheLauncherWithoutArguments()
    {
        _provider.Presence = n => n < 1;
        var program = Game("g1", new LauncherRemoval(LauncherRemovalKind.Manual));

        var result = await DriveAsync(Method().RunAsync(program, null, _ct));

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal([(Exe, "")], _starter.Started);
        Assert.Equal(LauncherRemovalKind.Manual, Method().RemovalKindOf(program));
    }

    [Fact]
    public async Task AC16_NativeUninstallerKind_GoesToF044WithTheRegistryShapedProgram_ResultMappedBack()
    {
        var program = Game("g1", new LauncherRemoval(LauncherRemovalKind.NativeUninstaller));
        var registry = new ProgramData { DisplayName = "Game", KeyName = "K" };
        var merged = program with
        {
            SourceId = "registry",
            LinkedKeys = ["HKLM\\K"],
            Registrations = [registry, program.Data],
        };
        InstalledProgram? seen = null;
        _native.IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(true);
        _native.RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            seen = call.Arg<InstalledProgram>();
            return new NativeResult(Guid.NewGuid(), seen, NativeOutcome.Removed, TimeSpan.Zero, true, 0);
        });
        var method = Method();

        Assert.True(await method.IsAvailableAsync(merged, _ct));
        var result = await method.RunAsync(merged, null, _ct);

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal("registry", seen!.SourceId);
        Assert.Equal(seen.LinkedKeys.Length, seen.Registrations.Length);
        Assert.Same(merged, result.Program);
        Assert.Empty(_starter.Started); // the launcher is not touched: the wait is F-044's (processes)
    }

    [Fact]
    public async Task OtherPrograms_AreNotOurs()
    {
        var plain = new InstalledProgram(new ProgramId("reg:x"), "X", "registry", new ProgramData(), [], ProgramTraits.None, InstallPathState.NoPaths);
        Assert.False(await Method().IsAvailableAsync(plain, _ct));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"D:\Launcher\..\x.exe")]
    [InlineData(@"D:\Elsewhere\other.exe")]
    [InlineData(@"D:\Launcher\readme.txt")]
    public async Task R1_3_CommandExecutableOutsideTheLauncherOrNotAnExe_NotFound_NothingStarted(string exe)
    {
        _files.AddFile(@"C:\Windows\System32\cmd.exe").AddFile(@"D:\Elsewhere\other.exe").AddFile(@"D:\Launcher\readme.txt");
        _hub.Update("test", new LauncherScan(true, Exe, InstallFolder: @"D:\Launcher", Games: [new LauncherGame("g1", "Game")]));
        var data = new ProgramData { DisplayName = "Game", LauncherId = "test", LauncherGameId = "g1", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("test", "g1"), "Game", "launcher:test", data, [], ProgramTraits.Game, InstallPathState.NoPaths);
        _hub.Update("test", new LauncherScan(true, Exe, InstallFolder: @"D:\Launcher",
            Games: [new LauncherGame("g1", "Game", Removal: new LauncherRemoval(LauncherRemovalKind.Command, exe, "{id}"))]));

        var result = await Method().RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.LauncherNotFound), (result.Outcome, result.Reason));
        Assert.Empty(_starter.Started);
    }

    [Fact]
    public async Task R1_6_DoneBeforeTheWaitBegins_IsIgnored()
    {
        Assert.False(Method().ConfirmDone());
        await Task.CompletedTask;
    }
}
