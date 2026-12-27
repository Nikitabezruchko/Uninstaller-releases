namespace Uninstaller.Core.Programs.Store;

/// <summary>F-019 FR-7: a Store package whose state is "unavailable" (e.g. its disk is offline) is Broken. Other states are only data.
/// Can only ADD a trait; Store records have no registry keys, so nothing here can touch a registry cleanup.</summary>
public sealed class StoreProgramClassifier : IProgramClassifier
{
    public ProgramClassification Classify(InstalledProgram program, ClassificationContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        return program.Data is { InstallerType: InstallerType.Store, PackageState: PackageHealth.Unavailable }
            ? new ProgramClassification(ProgramTraits.Broken, InstallPathState.Missing)
            : new ProgramClassification(ProgramTraits.None);
    }
}
