namespace Uninstaller.Core.Programs.Games;

/// <summary>F-067: turns the detector's mark into a trait. A system component is never a game (S-15). Stateless, thread-safe, no I/O.</summary>
public sealed class DetectionClassifier : IProgramClassifier
{
    public ProgramClassification Classify(InstalledProgram program, ClassificationContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        var data = program.Data;
        var traits = data.Detected switch
        {
            DetectedKind.Game when !data.SystemComponent && data.LauncherRole == LauncherRole.None => ProgramTraits.Game,
            DetectedKind.Launcher => ProgramTraits.Launcher,
            DetectedKind.AntiCheat => ProgramTraits.AntiCheat,
            _ => ProgramTraits.None,
        };
        return new ProgramClassification(traits);
    }
}
