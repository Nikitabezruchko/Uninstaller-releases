namespace Uninstaller.Core.Programs;

public sealed record ProgramClassification(ProgramTraits Traits, InstallPathState PathState = InstallPathState.NoPaths);

/// <summary>Per-snapshot context: the local date (computed once) and the path-existence session shared by all programs.</summary>
public sealed record ClassificationContext(DateOnly Today, InstallPathSession Paths);

/// <summary>Computes traits. Must be thread-safe: the catalog classifies programs in parallel.</summary>
public interface IProgramClassifier
{
    ProgramClassification Classify(InstalledProgram program, ClassificationContext context);
}
