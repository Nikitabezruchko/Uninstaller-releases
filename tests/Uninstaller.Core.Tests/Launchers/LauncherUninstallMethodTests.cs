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

    public Exception? Failure { get; set; }

    public Task<UnelevatedStartResult> StartAsync(string executable, string arguments, CancellationToken ct)
    {
        Started.Add((executable, arguments));
        return Failure is null ? Task.FromResult(Answer) : Task.FromException<UnelevatedStartResult>(Failure);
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

    /// <summary>The user removes the game in the launcher: the screen must say so instead of pointing at an uninstaller window.</summary>
    [Theory]
    [InlineData(LauncherRemovalKind.Manual, "", true)]
    [InlineData(LauncherRemovalKind.Command, "--uninstall g1", false)]
    public async Task FR8_ManualMode_OpensTheLauncherWithoutArguments_AndSaysItIsByHand(LauncherRemovalKind kind, string arguments, bool byHand)
    {
        _provider.Presence = n => n < 1;
        var program = Game("g1", new LauncherRemoval(kind, ArgumentsTemplate: kind == LauncherRemovalKind.Command ? "--uninstall {id}" : null));
        var progress = new List<UninstallerProgress>();

        var result = await DriveAsync(Method().RunAsync(program, new Uninstall.WorkflowFixture.SyncProgress<UninstallerProgress>(progress.Add), _ct));

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal([(Exe, arguments)], _starter.Started);
        Assert.NotEmpty(progress);
        Assert.All(progress, p => Assert.Equal(byHand, p.ByHand));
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

    /// <summary>"Check again" after the wait: the presence mark of the launcher decides, nothing is started, and unknown is never "removed".</summary>
    [Theory]
    [InlineData("gone", NativeOutcome.Removed, true)]
    [InlineData("present", NativeOutcome.Unconfirmed, false)]
    [InlineData("unreadable", NativeOutcome.Unconfirmed, false)]
    public async Task CheckAgain_ThePresenceMarkDecides(string mark, NativeOutcome outcome, bool gone)
    {
        _provider.Presence = _ => mark switch
        {
            "gone" => false,
            "present" => true,
            _ => throw new SystemIoException(IoErrorKind.Busy, @"D:\Launcher\manifest"),
        };
        var previous = new NativeResult(Guid.NewGuid(), Game("g1"), NativeOutcome.Unconfirmed, TimeSpan.FromMinutes(15), false);

        var result = await Method().RecheckAsync(previous, _ct);

        Assert.Equal((outcome, gone), (result.Outcome, result.EntryGone));
        Assert.Empty(_starter.Started);
        Assert.Equal(previous.OperationId, Assert.Single(_journal.Entries).OperationId);
    }

    [Fact]
    public async Task CheckAgain_OfAGameWithItsOwnUninstaller_GoesToF044()
    {
        var game = Game("g1", new LauncherRemoval(LauncherRemovalKind.NativeUninstaller));
        var merged = game with { SourceId = "registry", LinkedKeys = ["HKLM\\K"], Registrations = [new ProgramData { DisplayName = "Game", KeyName = "K" }, game.Data] };
        _native.RecheckAsync(Arg.Any<NativeResult>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<NativeResult>() with { Outcome = NativeOutcome.Removed });
        var previous = new NativeResult(Guid.NewGuid(), merged, NativeOutcome.Unconfirmed, TimeSpan.Zero, false);

        var result = await Method().RecheckAsync(previous, _ct);

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Same(merged, result.Program);
        await _native.Received(1).RecheckAsync(Arg.Is<NativeResult>(r => r.Program.Registrations.Length == 1), Arg.Any<CancellationToken>());
        Assert.Equal(0, _provider.PresenceCalls);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 5)]
    public async Task LauncherDoesNotStart_StartFailedAtOnce_WithTheSystemCode(bool throws, int? code)
    {
        _starter.Failure = throws ? new InvalidOperationException("no shell") : null;
        _starter.Answer = new UnelevatedStartResult(UnelevatedStartState.StartFailed, code);

        var result = await Method().RunAsync(Game("g1"), null, _ct); // the clock stands still: there is no waiting

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.SystemError, code), (result.Outcome, result.Reason, result.SystemError));
        Assert.False(result.EntryGone);
        Assert.Equal(JournalActionKind.UninstallerFinished, _journal.Entries[^1].Kind);
    }

    /// <summary>F-058: what the dialog says must be what the run does — nothing certain is said about a game no successful scan knows.</summary>
    [Fact]
    public async Task Check_SaysTheReasonOfTheRun_AndNothingIsStarted()
    {
        var unknown = Game("g1") with { Data = new ProgramData { LauncherId = "test", LauncherGameId = "other", LauncherRole = LauncherRole.Game } };
        var plain = new InstalledProgram(new ProgramId("reg:x"), "X", "registry", new ProgramData(), [], ProgramTraits.None, InstallPathState.NoPaths);

        Assert.Equal(NativeReason.UnknownRegistration, (await Method().CheckAsync(unknown, _ct)).Reason);
        Assert.Equal(NativeReason.UnsupportedSource, (await Method().CheckAsync(plain, _ct)).Reason);
        Assert.Equal(NativeReason.InvalidGameId, (await Method().CheckAsync(Game("5; calc"), _ct)).Reason);
        Assert.Equal(Exe, (await Method().CheckAsync(Game("g1"), _ct)).Executable);
        _files.InjectFault(FakeFileSystemOperation.GetEntry, Exe, IoErrorKind.Busy, times: 2);
        Assert.Equal(NativeReason.CheckError, (await Method().CheckAsync(Game("g1"), _ct)).Reason); // unreadable is not "no launcher"
        Assert.Empty(_starter.Started);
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
}
