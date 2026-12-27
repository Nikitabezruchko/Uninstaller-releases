using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Launchers;

/// <summary>F-068: the Game/Launcher traits from the launcher fields of the data (set by a provider record, kept through the merge into
/// an Uninstall entry). The roots holder is hidden and never searched. Stateless, thread-safe.</summary>
public sealed class LauncherClassifier : IProgramClassifier
{
    public ProgramClassification Classify(InstalledProgram program, ClassificationContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        var traits = program.Data.LauncherRole switch
        {
            LauncherRole.Game => ProgramTraits.Game,
            LauncherRole.Launcher => ProgramTraits.Launcher,
            LauncherRole.RootsHolder => ProgramTraits.Hidden | ProgramTraits.NoLeftoverSearch,
            _ => ProgramTraits.None,
        };
        return new ProgramClassification(traits);
    }
}
