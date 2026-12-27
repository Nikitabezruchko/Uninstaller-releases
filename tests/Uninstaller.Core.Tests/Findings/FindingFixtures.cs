using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>Programs A (primary), G (additional), B (outside the set) and small builders for F-009 tests.</summary>
internal static class FindingFixtures
{
    public static readonly ProgramId A = new("A");
    public static readonly ProgramId G = new("G");
    public static readonly ProgramId B = new("B");

    public static RemovalTargets Targets() => new(A, [G]);

    public static FileSystemTarget Folder(string path = @"C:\Users\u\AppData\Roaming\Discord") => new(TestPaths.File(path), IsDirectory: true);

    public static FileSystemTarget File(string path) => new(TestPaths.File(path), IsDirectory: false);

    /// <summary>Anchor evidence (cap High).</summary>
    public static Evidence Anchor(ProgramId program, Confidence confidence = Confidence.High, string source = @"C:\Apps\Discord") =>
        new(EvidenceKind.PathInsideInstallRoot, confidence, program, source, [new(EvidenceDataKeys.Root, source)]);

    public static Candidate Candidate(FindingGroup group, params Evidence[] evidence) => new(Folder(), group, evidence);

    public static Finding Create(
        RemovalTargets targets,
        RemovalTarget owner,
        FindingGroup group,
        Confidence confidence,
        SkipReason? skip = null,
        FindingTarget? target = null)
    {
        var candidate = new Candidate(target ?? Folder(), group, [Anchor(owner.Program, confidence)]);
        return Finding.Create(candidate, owner, targets, skipReason: skip);
    }

    public static SkipReason OwnedBy(ProgramId id, string name) =>
        SkipReason.PossiblyOwnedBy([new ConflictingProgram(id, name, [Anchor(id, source: @"C:\Program Files\" + name)])]);
}
