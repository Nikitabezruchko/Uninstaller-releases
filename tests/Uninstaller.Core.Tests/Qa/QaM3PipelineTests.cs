using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>
/// M-3 QA on fakes (S-17), the whole pipeline: real catalog, anchors, providers, guard, executor, quarantine and restore.
/// Covers search → quarantine → restore, P-19/safety-1 T-1..T-6 and F-058 AC-6/AC-7 with the real command parser.
/// </summary>
public sealed class QaM3PipelineTests
{
    private const string Roaming = @"C:\Users\u\AppData\Roaming";
    private const string Local = @"C:\Users\u\AppData\Local";
    private const string Install = @"C:\Program Files\Zephyr";
    private const string Uninstaller = Install + @"\unins000.exe";
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;

    private readonly World _w = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Describe(Finding f) => f.Target switch
    {
        FileSystemTarget t => t.Path.Value,
        RegistryKeyTarget k => $@"{k.Key.Hive}\{k.Key.OriginalSubKey}",
        _ => f.Target.ToString()!,
    };

    private void AddZephyr()
    {
        _w.AddProgram("Zephyr", "Zephyr", Install, $"\"{Uninstaller}\"");
        _w.Fs.AddFile(Uninstaller).AddFile(Install + @"\Zephyr.exe", "exe").AddFile(Install + @"\plugins\a\b\deep.dll", "deep")
            .AddFile(Roaming + @"\Zephyr\settings.json", "{}").AddFile(Roaming + @"\Zephyr\Профиль Ёж\данные.txt", "юникод")
            .AddDirectory(Roaming + @"\Zephyr\empty").AddFile(Local + @"\Zephyr\cache.bin", "cache")
            .AddFile(@"D:\UserData\precious.txt", "precious").AddJunction(Local + @"\Zephyr\link", @"D:\UserData");
        _w.Registry.AddValue(Cu, View, @"Software\Zephyr", "Theme", RegistryValue.String("dark"));
        _w.Registry.AddValue(Cu, View, @"Software\Zephyr\Window\Main", "W", RegistryValue.DWord(800));
        _w.Registry.AddKey(Cu, View, @"Software\Zephyr\Empty");
    }

    private void UninstallerRemovesItsOwn(string key, string folder) => _w.Runner.OnRun = (_, _) =>
    {
        _w.RemoveProgram(key);
        _w.DeleteTree(folder);
        return 0;
    };

    // ---- search → quarantine → restore ----

    [Fact]
    public async Task SearchQuarantineRestore_EverythingSelectedComesBackExactly()
    {
        var (before, _) = await RemoveAllAndRestoreAsync();

        Assert.Equal(before, _w.State());
    }

    /// <summary>A record made by the real removal pipeline restores without any conflict (F-040 AC-1, US-1).</summary>
    [Fact]
    [Trait("Bug", "BUG-M3-01")]
    public async Task SearchQuarantineRestore_RegistryTreeRemovedElementWise_EveryItemReportsRestored()
    {
        var (_, restored) = await RemoveAllAndRestoreAsync();

        var failed = restored.Where(i => i.Outcome.Status != RestoreStatus.Restored).Select(i => $"{i.Id.Number} {i.Outcome.Status} {i.Outcome.Reason}");
        Assert.Equal("", string.Join("; ", failed));
    }

    private async Task<(List<string> Before, List<RestoreItemResult> Restored)> RemoveAllAndRestoreAsync()
    {
        AddZephyr();
        var before = new List<string>();
        _w.Runner.OnRun = (_, _) =>
        {
            _w.RemoveProgram("Zephyr");
            _w.DeleteTree(Install);
            before.AddRange(_w.State());
            return 0;
        };
        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var selection = scan.All.Where(f => f.IsSelectable).Select(scan.IdOf).ToHashSet();

        var summary = (await session.ExecuteAsync(selection, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.False(_w.Fs.Exists(Roaming + @"\Zephyr"));
        Assert.False(_w.Fs.Exists(Local + @"\Zephyr"));
        Assert.False(_w.Registry.KeyExists(Cu, View, @"Software\Zephyr"));
        Assert.True(_w.Fs.Exists(@"D:\UserData\precious.txt"));
        Assert.Empty(_w.Q.MutationsUnder(@"D:\UserData"));
        Assert.DoesNotContain(_w.Mutations.HardDeletions, m => !m.Target.StartsWith(Install, StringComparison.OrdinalIgnoreCase)
            && !m.Target.Contains(@"Software\Zephyr", StringComparison.OrdinalIgnoreCase)
            && !m.Target.Contains(@"\Uninstall\", StringComparison.OrdinalIgnoreCase));
        await session.DisposeAsync();

        using var restore = new RestoreExecutor(_w.Q.CreateStore(), [new FileRemovalHandler(), new RegistryRemovalHandler()],
            _w.Journal, _w.Catalog, _w.Anchors);
        await _w.Catalog.RefreshAsync(null, Ct);
        var operations = (await _w.Q.CreateStore().EnumerateAsync(Ct)).Select(r => r.OperationId).Distinct().ToList();
        Assert.NotEmpty(operations);
        var items = new List<RestoreItemResult>();
        foreach (var operation in operations)
        {
            var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);
            Assert.Null(restored.RecordError);
            items.AddRange(restored.Items);
        }

        return (before, items);
    }

    // ---- P-19 T-1 (AC-28, realistic layout) ----

    [Fact]
    public async Task T1_DiscordRemoved_GameInsideSteamWithItsOwnDiscordFolder_Untouched()
    {
        const string discord = Local + @"\Discord";
        const string game = Steam + @"\steamapps\common\Some Game";
        _w.AddProgram("Discord", "Discord", discord, $"\"{discord}\\Update.exe\" --uninstall");
        _w.Fs.AddFile(discord + @"\Update.exe").AddFile(Roaming + @"\discord\settings.json", "{}");
        _w.AddProgram("Steam", "Steam", Steam, $"\"{Steam}\\uninstall.exe\"");
        _w.AddProgram("Steam App 1", "Some Game", game, $"\"{Steam}\\steam.exe\" steam://uninstall/1");
        _w.Fs.AddFile(Steam + @"\steam.exe").AddFile(Steam + @"\uninstall.exe").AddFile(game + @"\game.exe")
            .AddFile(game + @"\discord-rpc.dll", "rpc").AddFile(game + @"\Discord\discord-rpc.dll", "rpc");
        UninstallerRemovesItsOwn("Discord", discord);

        var (session, result) = await _w.RunAsync("Discord");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        Assert.DoesNotContain(scan.All, f => f.IsSelectable && Describe(f).StartsWith(Steam, StringComparison.OrdinalIgnoreCase));
        var summary = (await session.ExecuteAsync(scan.All.Where(f => f.IsSelectable).Select(scan.IdOf).ToHashSet(), Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.Empty(_w.Q.MutationsUnder(Steam));
        Assert.True(_w.Fs.Exists(game + @"\Discord\discord-rpc.dll"));
    }

    // ---- P-19 T-2 ----

    [Fact]
    public async Task T2_ErrorThenSearch_ProgramInstalledInsideTheTargetFolder_IsSkippedAndFolderNotRemovedWhole()
    {
        AddZephyr();
        const string nested = Install + @"\Addon";
        _w.AddProgram("Addon", "Other Addon", nested, $"\"{nested}\\uninstall.exe\"");
        _w.Fs.AddFile(nested + @"\uninstall.exe").AddFile(nested + @"\addon.dll", "a");
        _w.Runner.OnRun = (_, _) => 1603;
        _w.Answers.Enqueue(UninstallerResultAnswer.SearchLeftovers);

        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        Assert.DoesNotContain(scan.All, f => f.IsSelectable && Describe(f).StartsWith(nested, StringComparison.OrdinalIgnoreCase));
        await session.ExecuteAsync(scan.All.Where(f => f.IsSelectable).Select(scan.IdOf).ToHashSet(), Ct);

        Assert.True(_w.Fs.Exists(nested + @"\addon.dll"));
        Assert.True(_w.Fs.Exists(nested + @"\uninstall.exe"));
        Assert.Empty(_w.Q.MutationsUnder(nested));
    }

    // ---- P-19 T-3 ----

    [Fact]
    public async Task T3_TwoProgramsOfOnePublisher_SharedPublisherFolderStays()
    {
        const string one = @"C:\Program Files\Vendor\One";
        const string two = @"C:\Program Files\Vendor\Two";
        _w.AddProgram("One", "Vendor One", one, $"\"{one}\\un.exe\"", "Vendor");
        _w.AddProgram("Two", "Vendor Two", two, $"\"{two}\\un.exe\"", "Vendor");
        _w.Fs.AddFile(one + @"\un.exe").AddFile(two + @"\un.exe").AddFile(Roaming + @"\Vendor\shared.cfg", "s")
            .AddFile(Roaming + @"\Vendor\Vendor Two\two.cfg", "2");
        _w.Registry.AddValue(Cu, View, @"Software\Vendor\Vendor Two", "v", RegistryValue.String("2"));
        UninstallerRemovesItsOwn("One", one);

        var (session, result) = await _w.RunAsync("Vendor One");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        await session.ExecuteAsync(scan.All.Where(f => f.IsSelectable).Select(scan.IdOf).ToHashSet(), Ct);

        Assert.True(_w.Fs.Exists(Roaming + @"\Vendor\shared.cfg"));
        Assert.True(_w.Fs.Exists(Roaming + @"\Vendor\Vendor Two\two.cfg"));
        Assert.True(_w.Fs.Exists(two + @"\un.exe"));
        Assert.True(_w.Registry.KeyExists(Cu, View, @"Software\Vendor\Vendor Two"));
    }

    // ---- P-19 T-4 ----

    [Fact]
    public async Task T4_ProgramGoneBetweenConfirmationAndPreparation_AlreadyRemoved_FindsByTheSnapshotAnchors()
    {
        AddZephyr();
        var session = await _w.StartAsync("Zephyr");
        _w.RemoveProgram("Zephyr");

        var result = await session.RunUntilScanAsync(Ct);

        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        Assert.Empty(_w.Runner.Calls);
        Assert.Contains(scan.All, f => Describe(f).Equals(Roaming + @"\Zephyr", StringComparison.OrdinalIgnoreCase));
        var summary = (await session.DeclineAsync())!;
        Assert.Equal(NativeOutcome.AlreadyRemoved, summary.Native!.Outcome);
    }

    // ---- P-19 T-5 ----

    [Fact]
    public async Task T5_CatalogSourceFailsInPhaseTwo_NothingRemoved_JournalSaysFailed()
    {
        AddZephyr();
        UninstallerRemovesItsOwn("Zephyr", Install);
        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            _w.Registry.DenyAccess(RegistryHive.LocalMachine, view, UninstallKeyBuilder.MachineRoot);
        }

        var mutations = _w.Mutations.All.Count;
        var summary = (await session.ExecuteAsync(scan.DefaultSelection, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Failed, summary.End);
        Assert.Equal("CatalogRefreshFailed", summary.Code);
        Assert.Equal(mutations, _w.Mutations.All.Count);
        Assert.Equal(JournalActionKind.WorkflowFinished, _w.Journal.Entries[^1].Kind);
        Assert.Equal("Failed", _w.Journal.Entries[^1].Data["end"]);
    }

    // ---- P-19 T-6 ----

    [Fact]
    public async Task T6_DisposedWhileRemoving_StopsBetweenItems_MovedOnesAreRecorded_SlotFreedAfterwards()
    {
        AddZephyr();
        UninstallerRemovesItsOwn("Zephyr", Install);
        var (session, result) = await _w.RunAsync("Zephyr");
        var scan = result.Scan ?? throw new InvalidOperationException($"Ended: {result.Finished}");
        var selection = scan.All.Where(f => f.IsSelectable).Select(scan.IdOf).ToHashSet();
        Task? disposing = null;
        _w.Fs.OnOperation = (operation, path) =>
        {
            if (disposing is null && path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase)
                && operation.ToString().Contains("Quarantine", StringComparison.Ordinal))
            {
                disposing = session.DisposeAsync().AsTask();
                // Lets the lifetime cancellation arrive while the first item is being moved. 200 ms was too short on a
                // loaded machine (the run then completed before the cancel was observed): M-4 round 1 stabilisation.
                Thread.Sleep(1500);
            }
        };

        var summary = (await session.ExecuteAsync(selection, Ct)).Summary!;
        Assert.NotNull(disposing);
        await disposing;

        Assert.Equal(WorkflowEnd.Cancelled, summary.End);
        var statuses = summary.Removal!.Items.Select(i => i.Status).ToList();
        Assert.Contains(RemovalStatus.NotExecuted, statuses);
        Assert.Contains(RemovalStatus.Quarantined, statuses);
        var recorded = (await _w.Q.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items).ToList();
        Assert.NotEmpty(recorded);
        Assert.Contains(_w.Journal.Entries, e => e.Kind == JournalActionKind.RemovalItemResult);
        foreach (var item in summary.Removal.Items.Where(i => i.Status == RemovalStatus.NotExecuted))
        {
            var target = Describe(item.Finding);
            Assert.True(item.Finding.Target is RegistryKeyTarget key ? _w.Registry.KeyExists(key.Key.Hive, View, key.Key.OriginalSubKey)
                : item.Finding.Target is not FileSystemTarget || _w.Fs.Exists(target), target);
        }

        Assert.NotNull(_w.Workflow.TryStart(new UninstallRequest(summary.Program, _w.Catalog.Current, _w.Interaction)));
    }

    // ---- F-058 AC-6 / AC-7 with the real parser (review M-3 R1-3) ----

    [Theory]
    [InlineData(null, NativeReason.MissingCommand)]
    [InlineData("\"C:\\Program Files\\Zephyr\\missing.exe\"", NativeReason.MissingFile)]
    public async Task F058_AC06_07_UnusableUninstaller_ReasonWithoutStartingAnything(string? command, NativeReason reason)
    {
        AddZephyr();
        var key = UninstallKeyBuilder.Machine64(_w.Registry, "Broken");
        if (command is null)
        {
            key.Text("DisplayName", "Broken");
        }
        else
        {
            key.Program("Broken", command);
        }

        await _w.Catalog.LoadAsync(Ct);
        var program = _w.Catalog.Current.Programs.Single(p => p.DisplayName == "Broken");

        var check = await _w.Method.CheckAsync(program, Ct);

        Assert.Null(check.Executable);
        Assert.Equal(reason, check.Reason);
        Assert.Empty(_w.Runner.Calls);
        Assert.Empty(_w.Journal.Entries);
    }

    [Fact]
    public async Task F058_AC06_StoreProgram_UnknownRegistration_AndValidOneReturnsItsExecutable()
    {
        AddZephyr();
        await _w.Catalog.LoadAsync(Ct);
        var program = _w.Catalog.Current.Programs.Single(p => p.DisplayName == "Zephyr");

        var valid = await _w.Method.CheckAsync(program, Ct);
        var store = await _w.Method.CheckAsync(program with { SourceId = "store" }, Ct);

        Assert.Equal(Uninstaller, valid.Executable, ignoreCase: true);
        Assert.Null(valid.Reason);
        Assert.Null(store.Executable);
        Assert.NotNull(store.Reason);
        Assert.Empty(_w.Runner.Calls);
    }

    /// <summary>The fake world of the workflow.</summary>
    internal sealed class World
    {
        private readonly AutoClock _clock = new();

        public World()
        {
            var normalizer = new PathNormalizer(Env, Fs);
            var reader = new RegistryUninstallReader(Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
            var checker = new InstallPathChecker(normalizer, Env, Fs, new ListLogger<InstallPathChecker>());
            Catalog = new ProgramCatalog([new RegistryProgramSource(reader)], [], [new BuiltInProgramClassifier()], checker, TestClock.Create(),
                new ListLogger<ProgramCatalog>());
            Anchors = new AnchorService(normalizer, Env, Fs, Registry, new FakePackageManager(), Q.Settings, [], new ListLogger<AnchorService>());
            var guard = new SafetyGuard(normalizer, Env, Fs, Registry, Q.Settings,
                [new ForeignRootRule(), new SharedFileRule(Registry, normalizer, new ListLogger<SharedFileRule>())], Q.GuardLog);
            var paths = new RegistryValuePathReader(normalizer);
            var scanner = new LeftoverScanner(
                [new FileLeftoverProvider(Env, Fs, Registry, normalizer, new ListLogger<FileLeftoverProvider>()),
                 new RegistryLeftoverProvider(Registry, Fs, Env, normalizer, paths, new ListLogger<RegistryLeftoverProvider>())],
                guard, Q.Settings, new FolderConsolidator(Fs, Registry, Env, normalizer, paths, new ListLogger<FolderConsolidator>()),
                new ScanOptions(2), Q.Clock, new ListLogger<LeftoverScanner>());
            var executor = new RemovalExecutor(Fs, Registry, Env, normalizer, guard, Q.CreateStore(), Journal,
                [new FileRemovalHandler(), new RegistryRemovalHandler()], new ListLogger<RemovalExecutor>());
            Method = new RegistryUninstallMethod(Fs, Env, Registry, Runner, Journal, _clock, new ListLogger<RegistryUninstallMethod>(), Q.Settings, new FakeMsiInstaller(), new FakePackageManager(), new FakePackageRemover());
            Workflow = new UninstallWorkflow([Method], [], Anchors, new ProgramCatalogRefresh(Catalog, new ListLogger<ProgramCatalogRefresh>()),
                scanner, executor, Journal, TimeProvider.System, new ListLogger<UninstallWorkflow>());
            Interaction.AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>())
                .Returns(_ => Answers.Count > 0 ? Answers.Dequeue() : UninstallerResultAnswer.Finish);
        }

        public QuarantineWorld Q { get; } = new();

        public FakeFileSystem Fs => Q.Fs;

        public FakeRegistry Registry => Q.System.Registry;

        public FakeSystemEnvironment Env => Q.System.Environment;

        public MutationLog Mutations => Q.Mutations;

        public RecordingJournal Journal => Q.Journal;

        public ProgramCatalog Catalog { get; }

        public AnchorService Anchors { get; }

        public RegistryUninstallMethod Method { get; }

        public FakeProcessRunner Runner { get; } = new();

        public IUninstallInteraction Interaction { get; } = Substitute.For<IUninstallInteraction>();

        public Queue<UninstallerResultAnswer> Answers { get; } = new();

        public UninstallWorkflow Workflow { get; }

        public void AddProgram(string key, string name, string location, string uninstall, string? publisher = null)
        {
            var builder = UninstallKeyBuilder.Machine64(Registry, key).Program(name, uninstall).Text("InstallLocation", location);
            if (publisher is not null)
            {
                builder.Text("Publisher", publisher);
            }
        }

        public void RemoveProgram(string key) =>
            Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{key}");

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

        /// <summary>Every file (with its bytes), folder and link of the user data, and every key and value under HKCU\Software.</summary>
        public IReadOnlyList<string> State()
        {
            var state = new List<string>();
            foreach (var root in new[] { @"C:\Users\u", @"C:\Program Files", @"D:\UserData" })
            {
                var pending = new Stack<string>([root]);
                while (pending.TryPop(out var folder))
                {
                    if (!Fs.Exists(folder))
                    {
                        continue;
                    }

                    foreach (var entry in Fs.EnumerateDirectory(folder))
                    {
                        if (entry.IsReparsePoint)
                        {
                            state.Add($"link {entry.Path}");
                        }
                        else if (entry.IsDirectory)
                        {
                            state.Add($"dir {entry.Path}");
                            pending.Push(entry.Path);
                        }
                        else
                        {
                            state.Add($"file {entry.Path} {Convert.ToHexString(Fs.ReadAllBytes(entry.Path))}");
                        }
                    }
                }
            }

            var keys = new Stack<string>([@"Software\Zephyr"]);
            while (keys.TryPop(out var key))
            {
                if (!Registry.KeyExists(Cu, View, key))
                {
                    continue;
                }

                state.Add($"key {key}");
                foreach (var name in Registry.GetValueNames(Cu, View, key))
                {
                    var value = Registry.GetValueBytes(Cu, View, key, name)!;
                    state.Add($"value {key}|{name}|{value.TypeCode}|{Convert.ToHexString([.. value.Data])}");
                }

                foreach (var sub in Registry.GetSubKeyNames(Cu, View, key))
                {
                    keys.Push($@"{key}\{sub}");
                }
            }

            state.Sort(StringComparer.Ordinal);
            return state;
        }

        public async Task<UninstallSession> StartAsync(string name)
        {
            await Catalog.LoadAsync(Ct);
            var snapshot = Catalog.Current;
            var program = snapshot.Programs.Single(p => p.DisplayName == name);
            return Workflow.TryStart(new UninstallRequest(program, snapshot, Interaction)) ?? throw new InvalidOperationException("busy");
        }

        public async Task<(UninstallSession Session, PhaseOneResult Result)> RunAsync(string name)
        {
            var session = await StartAsync(name);
            return (session, await session.RunUntilScanAsync(Ct));
        }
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
