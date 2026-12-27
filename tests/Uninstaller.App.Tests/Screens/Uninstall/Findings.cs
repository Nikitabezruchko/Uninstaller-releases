using System.Collections.Immutable;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>Fake search results for the results screen (F-059) and the summary.</summary>
internal sealed class Findings
{
    private readonly PathNormalizer _normalizer;

    public Findings()
    {
        var system = FakeSystem.CreateDefault("u");
        _normalizer = new PathNormalizer(system.Environment, system.FileSystem);
        Targets = new RemovalTargets(Anchors("Discord"), [Anchors("Game A")]);
    }

    public RemovalTargets Targets { get; }

    public RemovalTarget Main => Targets.Primary;

    public RemovalTarget Extra => Targets.Additional[0];

    public Finding File(string path, Confidence confidence = Confidence.High, long? size = null, RemovalTarget? owner = null,
        FindingGroup group = FindingGroup.Files, SkipReason? skip = null) =>
        Make(new FileSystemTarget(_normalizer.Normalize(path, PathInputKind.Literal).Value!, IsDirectory: false),
            group, confidence, size, owner, skip);

    public Finding Folder(string path, Confidence confidence = Confidence.High, ContentMode mode = ContentMode.Whole,
        params Finding[] children) =>
        Make(new FileSystemTarget(_normalizer.Normalize(path, PathInputKind.Literal).Value!, IsDirectory: true),
                FindingGroup.Files, confidence, null, null, null)
            .WithChildren(children).WithContents(ContentPlan.Create(mode, [], [], true));

    public Finding Key(string subKey, Confidence confidence = Confidence.High) =>
        Make(new RegistryKeyTarget(
                _normalizer.NormalizeRegistryKey(RegistryHive.CurrentUser, RegistryView.Registry64, subKey, PathInputKind.Literal).Value!),
            FindingGroup.Registry, confidence, null, null, null);

    public SkipReason OwnedBy(string name)
    {
        var id = new ProgramId(name);
        return SkipReason.PossiblyOwnedBy([new ConflictingProgram(id, name, [new Evidence(EvidenceKind.NameToken, Confidence.Low, id, "x")])]);
    }

    /// <summary>Skipped for a reason the user has to know (unlike what belongs to other programs, S-06).</summary>
    public static SkipReason Driver() => SkipReason.Create(SkipReasonKind.AntiCheatDriver);

    public static WorkflowScan Scan(IEnumerable<Finding> findings, params FindingGroup[] notChecked) => new(new ScanResult(
        notChecked.Length == 0 ? ScanStatus.Completed : ScanStatus.Incomplete,
        [.. findings], [.. notChecked], [], ImmutableArray<RemovalTarget>.Empty, false, ScanSummary.Empty));

    public static LeftoverResultsViewModel Screen(IEnumerable<Finding> findings, bool showLow = true, params FindingGroup[] notChecked) =>
        new(Scan(findings, notChecked), "Discord", id => id.Value, showLow, ProgramTestData.Localizer(AppLanguage.Ru));

    public Finding Make(FindingTarget target, FindingGroup group, Confidence confidence, long? size, RemovalTarget? owner, SkipReason? skip)
    {
        var actual = owner ?? Main;
        var kind = confidence switch
        {
            Confidence.High => EvidenceKind.PathInsideInstallRoot,
            Confidence.Medium => EvidenceKind.ExactProgramName,
            _ => EvidenceKind.NameToken,
        };
        return Finding.Create(
            new Candidate(target, group, [new Evidence(kind, confidence, actual.Program, "x")]), actual, Targets, size, skip);
    }

    private static ProgramAnchors Anchors(string id) =>
        new(new ProgramId(id), id, ProgramTraits.None, [], [], [], [], [], [], NameProfile.Create(id, null, []), [], []);
}
