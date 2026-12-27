using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>
/// M-4 QA on fakes only (S-17): one removal run with every M-4 handler together (file, registry, service, task, firewall)
/// and a restore of the whole operation; a neighbour of each kind (other program's service/task/rule) must stay untouched.
/// Per-handler behaviour is covered by the developers' tests; this checks the handlers do not interfere with each other.
/// </summary>
public sealed class QaM4CrossSourceTests
{
    private const string Svc = "DiscordSvc";
    private const string TaskPath = @"\Discord\Update";
    private const string Rule = "Discord allow";
    private const string Foreign = @"C:\Other\other.exe";

    private readonly Uninstaller.Core.Tests.Removal.RemovalFixture _f = new();
    private readonly FakeServiceManager _svc = new();
    private readonly FakeTaskScheduler _tasks = new();
    private readonly FakeFirewall _fw = new();

    public QaM4CrossSourceTests()
    {
        _f.Fs.AddFile(Exe, "exe").AddFile(Foreign, "other");
        _f.World.Rules.Add(new ServiceReconcileRule(_svc, _f.World.System.Environment));
        _f.World.Rules.Add(new TaskReconcileRule(_tasks, _f.World.System.Environment));
        _f.World.Rules.Add(new FirewallReconcileRule(_fw, _f.World.System.Environment));
    }

    private IRemovalHandler[] Handlers() =>
    [
        new FileRemovalHandler(),
        new RegistryRemovalHandler(),
        new ServiceRemovalHandler(_svc, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<ServiceRemovalHandler>()),
        new TaskRemovalHandler(_tasks, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<TaskRemovalHandler>()),
        new FirewallRemovalHandler(_fw, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<FirewallRemovalHandler>()),
    ];

    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private Finding ServiceFinding()
    {
        var command = $"\"{Exe}\" --service";
        var evidence = new Evidence(EvidenceKind.ServiceExecutable, Confidence.High, _f.Targets.Primary.Program, $"service:{Svc}",
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand), new(EvidenceDataKeys.ServiceCommand, command)]);
        return Finding.Create(new Candidate(new ServiceTarget(Svc), FindingGroup.Services, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Finding TaskFinding(ScheduledTaskDefinition definition)
    {
        var action = definition.Actions[0];
        var evidence = new Evidence(EvidenceKind.TaskAction, Confidence.High, _f.Targets.Primary.Program, $"task:{definition.Path}#0",
        [
            new(EvidenceDataKeys.Exe, Exe),
            new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
            new(EvidenceDataKeys.TaskCommand, action.Path!),
            new(EvidenceDataKeys.TaskArguments, action.Arguments ?? string.Empty),
            new(EvidenceDataKeys.TaskIndex, "0"),
        ]);
        return Finding.Create(new Candidate(new ScheduledTaskTarget(definition.Path), FindingGroup.Tasks, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Finding RuleFinding(FirewallRuleDefinition at)
    {
        List<KeyValuePair<string, string>> data =
        [
            new(EvidenceDataKeys.Exe, Exe),
            new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
            new(EvidenceDataKeys.FirewallApplication, at.ApplicationName!),
            new(EvidenceDataKeys.FirewallDirection, FirewallLocations.DirectionText(at.Direction)),
            new(EvidenceDataKeys.FirewallAction, FirewallLocations.ActionText(at.Allow)),
            new(EvidenceDataKeys.FirewallProfiles, FirewallLocations.ProfilesText(at.Profiles)),
            new(EvidenceDataKeys.FirewallEnabled, FirewallLocations.EnabledText(at.Enabled)),
        ];
        var evidence = new Evidence(EvidenceKind.FirewallApplication, Confidence.High, _f.Targets.Primary.Program, $"firewall:{at.Name}", data);
        return Finding.Create(new Candidate(new FirewallRuleTarget(at.Name), FindingGroup.Firewall, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    [Fact]
    public async Task AllKindsInOneRun_AreQuarantinedTogether_NeighboursUntouched_AndRestoreBringsEverythingBack()
    {
        // Own objects of every kind plus a neighbour of the same kind that belongs to another program.
        var details = FakeServiceManager.Details(Svc, $"\"{Exe}\" --service", ServiceRunState.Running);
        _svc.Add(details).Add(FakeServiceManager.Details("OtherSvc", $"\"{Foreign}\"", ServiceRunState.Running));
        var task = new ScheduledTaskDefinition(TaskPath, true, false, [FakeTaskScheduler.Exec($"\"{Exe}\"", "--check")]);
        _tasks.Add(task).Add(@"\Other\Job", FakeTaskScheduler.Exec(Foreign));
        var rule = new FirewallRuleDefinition(Rule, "Discord", Exe, null, FirewallDirection.In, true, true, 7, FirewallRuleSource.Local);
        var neighbour = new FirewallRuleDefinition("Other allow", "Other", Foreign, null, FirewallDirection.In, true, true, 7, FirewallRuleSource.Local);
        _fw.Add(rule, FakeFirewall.DataOf(rule)).Add(neighbour, FakeFirewall.DataOf(neighbour));
        _f.Fs.AddFile(App + @"\data.bin", "data");
        _f.Registry.AddValue(Cu, View, Key, "Theme", RegistryValue.String("dark"));
        var items = new[]
        {
            _f.File(App + @"\data.bin"),
            _f.Reg(Key),
            ServiceFinding(),
            TaskFinding(task),
            RuleFinding(rule),
        };
        var store = _f.World.CreateStore();
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, store,
            _f.World.Journal, Handlers(), new ListLogger<RemovalExecutor>());

        var summary = await executor.ExecuteAsync(new(_f.Targets, [.. items]), Index(), cancellationToken: Ct);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Null(_svc.Find(Svc));
        Assert.Null(_tasks.Find(TaskPath));
        Assert.False(_f.Fs.Exists(App + @"\data.bin"));
        Assert.False(_f.Registry.KeyExists(Cu, View, Key));
        Assert.NotNull(_svc.Find("OtherSvc"));
        Assert.NotNull(_tasks.Find(@"\Other\Job"));
        Assert.True(_f.Fs.Exists(Foreign));
        Assert.Single((await store.EnumerateAsync(Ct)).Select(r => r.OperationId).Distinct());

        var operation = (await store.EnumerateAsync(Ct)).First().OperationId;
        using var restore = new RestoreExecutor(store, Handlers(), _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Null(restored.RecordError);
        Assert.All(restored.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.Equal(5, restored.Items.Count);
        Assert.Equal(ServiceRunState.Stopped, _svc.Find(Svc)!.State); // restored, never started (S-15)
        Assert.NotNull(_tasks.Find(TaskPath));
        Assert.True(_f.Fs.Exists(App + @"\data.bin"));
        Assert.True(_f.Registry.KeyExists(Cu, View, Key));
        Assert.NotNull(_fw.FindData(Rule));
        Assert.NotNull(_fw.FindData("Other allow"));
    }

    [Fact]
    public async Task Cancelled_BeforeTheRun_TouchesNothingOfAnyKind()
    {
        var details = FakeServiceManager.Details(Svc, $"\"{Exe}\" --service", ServiceRunState.Running);
        _svc.Add(details);
        var task = new ScheduledTaskDefinition(TaskPath, true, false, [FakeTaskScheduler.Exec($"\"{Exe}\"", "--check")]);
        _tasks.Add(task);
        var rule = new FirewallRuleDefinition(Rule, "Discord", Exe, null, FirewallDirection.In, true, true, 7, FirewallRuleSource.Local);
        _fw.Add(rule, FakeFirewall.DataOf(rule));
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard,
            _f.World.CreateStore(), _f.World.Journal, Handlers(), new ListLogger<RemovalExecutor>());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        try
        {
            var summary = await executor.ExecuteAsync(new(_f.Targets, [ServiceFinding(), TaskFinding(task), RuleFinding(rule)]), Index(),
                cancellationToken: cts.Token);
            Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.NotExecuted, i.Status));
        }
        catch (OperationCanceledException)
        {
            // an exception is an acceptable way to report a cancel; the state check below is what matters
        }

        Assert.NotNull(_svc.Find(Svc));
        Assert.NotNull(_tasks.Find(TaskPath));
        Assert.NotNull(_fw.FindData(Rule));
    }
}
