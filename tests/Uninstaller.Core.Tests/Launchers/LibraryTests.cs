using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Uninstall;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>F-069 on fakes (S-17): the library question, the choice list, the removal step and what the workflow does with the result.</summary>
public sealed class LibraryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static InstalledProgram Make(string id, string name, ProgramTraits traits = ProgramTraits.None, ProgramData? data = null) =>
        new(new ProgramId(id), name, "registry", (data ?? new ProgramData()) with { DisplayName = name }, [], traits, InstallPathState.Present);

    private static InstalledProgram Launcher(string id = "steam") =>
        Make("launcher", "Steam", ProgramTraits.Launcher, new ProgramData { LauncherId = id, LauncherRole = LauncherRole.Launcher });

    private static InstalledProgram Game(string id, string name, long? size = null, ProgramTraits traits = ProgramTraits.None, string launcher = "steam", string? gameId = null) =>
        Make(id, name, traits | ProgramTraits.Game, new ProgramData
        {
            LauncherId = launcher, LauncherRole = LauncherRole.Game, LauncherGameId = gameId ?? id, SizeBytes = size,
        });

    private static ImmutableArray<InstalledProgram> Sorted(IEnumerable<InstalledProgram> programs) => [.. programs.OrderBy(p => p.Id.Value, StringComparer.Ordinal)];

    private static InstalledProgram Primary(CatalogSnapshot snapshot) => snapshot.Programs.First(p => p.Data.LauncherRole == LauncherRole.Launcher || p.Id.Value == "app");

    private static CatalogSnapshot Snapshot(params InstalledProgram[] programs) =>
        new(1, Sorted(programs), ImmutableDictionary<string, SourceStatus>.Empty);

    private static LauncherLibraryPlanner Planner(string provider = "steam") =>
        new(new LauncherHub([new TestProvider(provider)]), new ListLogger<LauncherLibraryPlanner>());

    private sealed class Ui : IUninstallInteraction
    {
        public List<LibraryQuestion> Questions { get; } = [];

        public Queue<LibraryAnswer> Answers { get; } = new();

        public Queue<GameChoice> Choices { get; } = new();

        public List<GameChoiceRequest> Requests { get; } = [];

        public bool Cancel { get; set; }

        public Task<TAnswer> AskAsync<TAnswer>(UninstallQuestion<TAnswer> question, CancellationToken ct) where TAnswer : struct, Enum
        {
            if (question is LibraryQuestion library)
            {
                Questions.Add(library);
                if (Cancel)
                {
                    throw new OperationCanceledException();
                }

                return Task.FromResult((TAnswer)(object)(Answers.Count > 0 ? Answers.Dequeue() : LibraryAnswer.Keep));
            }

            return Task.FromResult(question.Conservative);
        }

        public Task<GameChoice> ChooseGamesAsync(GameChoiceRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Choices.Count > 0 ? Choices.Dequeue() : GameChoice.Closed);
        }
    }

    [Fact]
    public async Task AC01_QuestionShowsTheCountAndSizeWithoutS15Games_EscKeepsTheGames()
    {
        var ui = new Ui { Cancel = true };
        var snapshot = Snapshot(Launcher(), Game("g1", "A Game", 100), Game("g2", "B Game"), Game("redist", "Steamworks Common Redistributables", 5, ProgramTraits.NoLeftoverSearch));

        var plan = await Planner().PlanAsync(Primary(snapshot), snapshot, ui, Ct);

        var question = Assert.Single(ui.Questions);
        Assert.Equal(2, question.Count);
        Assert.Equal(100, question.KnownBytes);
        Assert.True(question.SizeIncomplete);
        Assert.Empty(plan.Chosen);
        Assert.Equal(2, plan.Offered);
        Assert.Empty(ui.Requests);
    }

    [Fact]
    public async Task AC02_NoGamesOrNotALauncher_NoQuestion()
    {
        var ui = new Ui();
        var noGames = Snapshot(Launcher());
        var notLauncher = Snapshot(Make("app", "Some App"), Game("g1", "A Game"));
        var xbox = Snapshot(Launcher("xbox"), Game("g1", "A Game", launcher: "xbox")); // no provider of that launcher: Store games are F-046's

        Assert.Same(LibraryPlan.None, await Planner().PlanAsync(Primary(noGames), noGames, ui, Ct));
        Assert.Same(LibraryPlan.None, await Planner().PlanAsync(Primary(notLauncher), notLauncher, ui, Ct));
        Assert.Same(LibraryPlan.None, await Planner().PlanAsync(Primary(xbox), xbox, ui, Ct));
        Assert.Empty(ui.Questions);
    }

    [Fact]
    public async Task AC03_ChoiceListHasEveryGameOnce_BackAsksAgain_UnofferedIdsAreIgnored()
    {
        var ui = new Ui();
        ui.Answers.Enqueue(LibraryAnswer.Choose);
        ui.Answers.Enqueue(LibraryAnswer.Choose);
        ui.Choices.Enqueue(GameChoice.Back);
        ui.Choices.Enqueue(GameChoice.Of([new ProgramId("g1"), new ProgramId("alien"), new ProgramId("g1")]));
        var games = Enumerable.Range(0, 500).Select(i => Game($"g{i}", $"Game {i:000}")).ToArray();
        var snapshot = Snapshot([Launcher(), .. games, Make("alien", "Alien")]);

        var plan = await Planner().PlanAsync(Primary(snapshot), snapshot, ui, Ct);

        Assert.Equal(2, ui.Questions.Count);
        Assert.All(ui.Requests, r => Assert.Equal(500, r.Games.Length));
        Assert.Equal("g1", Assert.Single(plan.Chosen).Id.Value);
    }

    // ---- the workflow ----

    private sealed class GameMethod(WorkflowFixture f) : INativeUninstallMethod
    {
        private int _running;

        public int MaxConcurrent { get; private set; }

        public Dictionary<string, NativeOutcome> Outcomes { get; } = [];

        public Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct) => Task.FromResult(true);

        public async Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
        {
            MaxConcurrent = Math.Max(MaxConcurrent, Interlocked.Increment(ref _running));
            f.Log("Game:" + program.Id.Value, 0);
            await Task.Yield();
            Interlocked.Decrement(ref _running);
            var outcome = Outcomes.GetValueOrDefault(program.Id.Value, NativeOutcome.Removed);
            return new NativeResult(Guid.NewGuid(), program, outcome, TimeSpan.Zero, outcome == NativeOutcome.Removed);
        }

        public Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct) => Task.FromResult(previous);
    }

    private sealed class FixedPlanner(WorkflowFixture f, Func<LibraryPlan> plan) : IAdditionalTargetPlanner
    {
        public Task<LibraryPlan> PlanAsync(InstalledProgram primary, CatalogSnapshot snapshot, IUninstallInteraction interaction, CancellationToken ct)
        {
            f.Log("Plan", 0);
            return Task.FromResult(plan());
        }
    }

    private (WorkflowFixture F, GameMethod Method, InstalledProgram[] Games) Arrange(int count, Func<InstalledProgram[], LibraryPlan>? plan = null, params string[] stillInstalled)
    {
        var f = new WorkflowFixture();
        var games = Enumerable.Range(1, count).Select(i => Game($"g{i}", $"Game {i}", 10 * i)).ToArray();
        f.Snapshot = f.Snapshot with { Programs = Sorted(f.Snapshot.Programs.AddRange(games)) };
        f.Fresh = f.Snapshot with { Version = 2, Programs = Sorted([f.Program, .. games.Where(g => stillInstalled.Contains(g.Id.Value))]) };
        var method = new GameMethod(f);
        f.Plugins.Add(new LibraryGamesRemovalStep([method], f.Catalog, new ListLogger<LibraryGamesRemovalStep>()));
        f.Library = new FixedPlanner(f, () => plan?.Invoke(games) ?? new LibraryPlan([.. games.Select(g => new LibraryGame(g.Id, g.DisplayName, g.Data.SizeBytes))], games.Length));
        return (f, method, games);
    }

    [Fact]
    public async Task AC07_ThreeGames_RemovedOneByOneBeforeTheLauncherUninstaller_AnchorsTakenBeforeTheFirst()
    {
        var (f, method, _) = Arrange(3);

        var (_, result) = await f.RunAsync();

        Assert.NotNull(result.Scan);
        Assert.Equal(["IsAvailable", "Plan", "Capture", "BuildIndex", "Game:g1", "Game:g2", "Game:g3", "Refresh", "Run", "Refresh", "BuildIndex", "Scan"], f.Calls);
        Assert.Equal(1, method.MaxConcurrent);
        await f.Anchors.Received(1).CaptureTargetsAsync(
            f.Snapshot, f.Program.Id, Arg.Is<IReadOnlyList<ProgramId>>(l => l.Count == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AC08_GameThatIsStillInstalled_IsNotSearchedAndIsNamedInTheSummary()
    {
        var (f, _, _) = Arrange(3, stillInstalled: "g2");

        var (session, result) = await f.RunAsync();

        var scan = Assert.IsType<WorkflowScan>(result.Scan);
        var request = (ScanRequest)f.Scanner.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ScanAsync").GetArguments()[0]!;
        Assert.Equal("g1,g3", string.Join(",", request.Targets.Additional.Select(t => t.Program.Value)));
        await f.Anchors.Received(1).BuildIndexAsync(
            f.Fresh, Arg.Is<RemovalTargets>(t => t.Additional.Count == 2), Arg.Any<CancellationToken>());
        var summary = await session.DeclineAsync();
        Assert.NotNull(summary);
        var library = summary.Library!;
        Assert.Equal((2, 0, 0), (library.Removed, library.Kept, library.GameFindings));
        var left = Assert.Single(library.NotRemoved);
        Assert.Equal(("g2", "Game 2"), (left.Id.Value, left.Name));
        Assert.NotNull(scan);
    }

    [Fact]
    public async Task R1_6_NoStepConfirmedTheGames_NoneOfThemIsASearchTarget_AndTheyAreNamedAsNotRemoved()
    {
        var (f, _, _) = Arrange(2);
        f.Plugins.Clear(); // the planner is registered, the removal step is not: nothing confirms a removal

        var (session, _) = await f.RunAsync();

        var request = (ScanRequest)f.Scanner.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ScanAsync").GetArguments()[0]!;
        Assert.Empty(request.Targets.Additional);
        var summary = await session.DeclineAsync();
        Assert.Equal(["g1", "g2"], summary!.Library!.NotRemoved.Select(g => g.Id.Value));
        Assert.Equal(0, summary.Library.Removed);
    }

    [Fact]
    public async Task R1_4_AChosenGameTheSessionDoesNotAccept_IsNamedAsNotRemoved_NotCountedAsKept()
    {
        var (f, _, _) = Arrange(1);
        var system = Game("sys", "System Runtime", traits: ProgramTraits.NoLeftoverSearch);
        f.Snapshot = f.Snapshot with { Programs = Sorted(f.Snapshot.Programs.Add(system)) };
        f.Library = new FixedPlanner(f, () => new LibraryPlan([new LibraryGame(system.Id, system.DisplayName, null)], 2));

        var (session, _) = await f.RunAsync();

        var summary = await session.DeclineAsync();
        Assert.Equal(["sys"], summary!.Library!.NotRemoved.Select(g => g.Id.Value));
        Assert.Equal(1, summary.Library.Kept);
    }

    [Fact]
    public async Task AC08_FR7_TheRecordDecides_AFailedMethodWithTheRecordStillThereIsNotRemoved_AFailedMethodWithTheRecordGoneIs()
    {
        var (f, method, _) = Arrange(2, stillInstalled: "g1");
        method.Outcomes["g1"] = NativeOutcome.Unconfirmed;
        method.Outcomes["g2"] = NativeOutcome.Error; // the record is gone all the same: the game is removed (FR-7)

        var (session, _) = await f.RunAsync();

        var summary = await session.DeclineAsync();
        Assert.Equal(["g1"], summary!.Library!.NotRemoved.Select(g => g.Id.Value));
        Assert.Equal(1, summary.Library.Removed);
    }

    [Fact]
    public async Task AC09_S15AndUnknownAndPrimaryAreNeverAdditionalTargets()
    {
        var (f, _, games) = Arrange(1);
        var system = Game("sys", "System Runtime", traits: ProgramTraits.NoLeftoverSearch);
        f.Snapshot = f.Snapshot with { Programs = Sorted(f.Snapshot.Programs.Add(system)) };
        f.Library = new FixedPlanner(f, () => new LibraryPlan(
            [new LibraryGame(system.Id, system.DisplayName, null), new LibraryGame(new ProgramId("unknown"), "?", null), new LibraryGame(f.Program.Id, "self", null)], 3));

        await f.RunAsync();

        await f.Anchors.Received(1).CaptureTargetsAsync(
            Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Is<IReadOnlyList<ProgramId>>(l => l.Count == 0), Arg.Any<CancellationToken>());
        Assert.NotEmpty(games);
    }

    [Fact]
    public async Task TheLibraryQuestionFailing_KeepsTheGamesAndTheWorkflowGoesOn()
    {
        var f = new WorkflowFixture();
        f.Library = Substitute.For<IAdditionalTargetPlanner>();
        f.Library.PlanAsync(Arg.Any<InstalledProgram>(), Arg.Any<CatalogSnapshot>(), Arg.Any<IUninstallInteraction>(), Arg.Any<CancellationToken>())
            .Returns<Task<LibraryPlan>>(_ => throw new InvalidOperationException("dialog failed"));

        var (_, result) = await f.RunAsync();

        Assert.NotNull(result.Scan);
        await f.Anchors.Received(1).CaptureTargetsAsync(
            Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Is<IReadOnlyList<ProgramId>>(l => l.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancelling_StopsBeforeTheNextGame_TheRemovedOneStaysRemoved()
    {
        var (f, method, _) = Arrange(3);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        f.Plugins.Clear();
        f.Plugins.Add(new LibraryGamesRemovalStep([new CancelAfterFirst(method, cts)], f.Catalog, new ListLogger<LibraryGamesRemovalStep>()));

        var session = f.Start();
        var result = await session.RunUntilScanAsync(cts.Token);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished!.End);
        Assert.Equal(["Game:g1"], f.Calls.Where(c => c.StartsWith("Game:", StringComparison.Ordinal)));
        var library = result.Finished.Library!;
        Assert.Equal(("Game:g1", 1), (Assert.Single(f.Calls, c => c.StartsWith("Game:", StringComparison.Ordinal)), library.Removed));
        Assert.Equal(["g2", "g3"], library.NotRemoved.Select(g => g.Id.Value)); // never reached = not removed
        Assert.Equal(0, library.Kept);
    }

    private sealed class CancelAfterFirst(GameMethod inner, CancellationTokenSource cts) : INativeUninstallMethod
    {
        public Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct) => inner.IsAvailableAsync(program, ct);

        public async Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
        {
            var result = await inner.RunAsync(program, waiting, ct);
            await cts.CancelAsync();
            return result;
        }

        public Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct) => inner.RecheckAsync(previous, ct);
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\Program Files", true)]
    [InlineData(@"C:\Program Files (x86)", true)]
    [InlineData(@"C:\ProgramData", true)]
    [InlineData(@"C:\Windows\System32", true)]
    [InlineData(@"C:\Users\u", true)]
    [InlineData(@"C:\Users\u\AppData\Local", true)]
    [InlineData(@"C:\Users\u\Documents", true)]
    [InlineData(@"C:\Users\u\Downloads", true)]
    [InlineData(@"C:\Program Files\Common Files", true)]
    [InlineData(@"C:\Program Files\WindowsApps", true)]
    [InlineData(@"\\?\C:\Windows", true)]
    [InlineData(@"\\server\share\Steam", true)]
    [InlineData(@"C:\PROGRA~1\Steam", true)]
    [InlineData(@"C:\Program Files (x86)\Steam", false)]
    [InlineData(@"D:\Steam", false)]
    [InlineData(@"C:\Users\u\AppData\Local\Riot Games", false)]
    public void P52_O3_BroadFoldersOwnNoExecutable(string folder, bool broad) =>
        Assert.Equal(broad, LauncherUninstallMethod.IsBroadFolder(folder));
}
