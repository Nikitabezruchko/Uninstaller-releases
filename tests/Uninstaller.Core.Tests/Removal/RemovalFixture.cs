using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Removal;

internal sealed class RemovalFixture
{
    internal const string App = @"C:\Users\u\AppData\Roaming\Discord";
    internal const string Exe = App + @"\Discord.exe";
    internal const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string Key = @"Software\Discord";
    internal const RegistryHive Cu = RegistryHive.CurrentUser;
    internal const RegistryView View = RegistryView.Registry64;
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal QuarantineWorld World { get; } = new();
    internal FakeFileSystem Fs => World.Fs;
    internal FakeRegistry Registry => World.System.Registry;
    internal PathNormalizer Normalizer => new(World.System.Environment, Fs);
    internal RemovalFixture()
    {
        var exe = Normalizer.Normalize(Exe, PathInputKind.Literal).Value!;
        var primary = new ProgramAnchors(new ProgramId("Discord"), "Discord", ProgramTraits.None, [], [exe],
            [], [], [], [], NameProfile.Create("Discord", null, []), [], []);
        Targets = new RemovalTargets(primary, [ProgramAnchors.Minimal(new ProgramId("Game"))]);
    }

    internal RemovalTargets Targets { get; set; }
    internal ForeignInstallIndex Index => new(Targets, 1, [], PathTrie.Build([]), []);
    internal ISafetyGuard Guard => new SafetyGuard(Normalizer, World.System.Environment, Fs, Registry, World.Settings,
        [new ForeignRootRule(), new SharedFileRule(Registry, Normalizer, new ListLogger<SharedFileRule>())], World.GuardLog);

    internal ListLogger<RemovalExecutor> Log { get; } = new();

    internal RemovalExecutor Executor(ISafetyGuard? guard = null, IJournal? journal = null, IRemovalHandler? handler = null) =>
        new(Fs, Registry, World.System.Environment, Normalizer, guard ?? Guard, World.CreateStore(),
            journal ?? World.Journal, handler is null ? [new FileRemovalHandler(), new RegistryRemovalHandler()] : [handler],
            Log);

    internal Finding File(string path, bool folder = false, RemovalTarget? owner = null) =>
        Find(new FileSystemTarget(Normalizer.Normalize(path, PathInputKind.Literal).Value!, folder), owner);

    internal Finding Find(FindingTarget target, RemovalTarget? owner = null)
    {
        owner ??= Targets.Primary;
        var evidence = new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, owner.Program, App,
            [new(EvidenceDataKeys.Root, App)], coversContents: true);
        return Finding.Create(new Candidate(target, FindingGroup.Files, [evidence]), owner, Targets);
    }

    internal Finding Reg(string subKey = Key, string? name = null, RegistryView view = View)
    {
        var key = World.Key(@"HKCU\" + subKey, view);
        if (name is null)
        {
            return Whole(Find(new RegistryKeyTarget(key)));
        }

        var evidence = new Evidence(EvidenceKind.ValueReferencesProgramExe, Confidence.High, Targets.Primary.Program, subKey,
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.ValueName, name)]);
        return Finding.Create(new Candidate(new RegistryValueTarget(key, name), FindingGroup.Startup, [evidence]), Targets.Primary, Targets);
    }

    internal static Finding Whole(Finding finding) => finding.WithContents(ContentPlan.Create(ContentMode.Whole, [], [], true));

    internal Task<RemovalSummary> Execute(params Finding[] items) =>
        Executor().ExecuteAsync(new(Targets, [.. items]), Index, cancellationToken: Ct);

    internal async Task<Finding> Scan(Finding root)
    {
        var walker = new FolderConsolidator(Fs, Registry, World.System.Environment, Normalizer,
            new RegistryValuePathReader(Normalizer), new ListLogger<FolderConsolidator>());
        var index = Index;
        var input = new ConsolidationInput(Guard, new SafetyContext { Index = index }, index, new OwnershipResolver(index, []),
            new HashSet<FindingTarget>(), 1);
        return Assert.Single(await walker.ConsolidateAsync([root], input, Ct));
    }
}
