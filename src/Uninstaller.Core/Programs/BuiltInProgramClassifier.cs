using Uninstaller.Core.Packages;

namespace Uninstaller.Core.Programs;

/// <summary>
/// F-017 FR-6…FR-11: 32-bit, hidden, system, no-leftover-search (S-15), broken, new. Game/Launcher/AntiCheat are set by E-09
/// classifiers. Stateless, thread-safe. NoLeftoverSearch is computed here only and does not depend on any setting.
/// </summary>
public sealed class BuiltInProgramClassifier : IProgramClassifier
{
    public ProgramClassification Classify(InstalledProgram program, ClassificationContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(context);
        var data = program.Data;
        var traits = ProgramTraits.None;
        if (data.Architecture == ProgramArchitecture.X86)
        {
            traits |= ProgramTraits.Is32Bit;
        }

        if (data.SystemComponent || data.DisplayName is null || !string.IsNullOrWhiteSpace(data.ParentKeyName))
        {
            traits |= ProgramTraits.Hidden;
        }

        if (SystemProgramRules.IsSystem(data) || IsSystemPackage(program))
        {
            traits |= ProgramTraits.System;
        }

        if ((traits & ProgramTraits.System) != 0 || data.SystemComponent)
        {
            traits |= ProgramTraits.NoLeftoverSearch;
        }

        if (data.InstallDate is { } date && date >= context.Today.AddDays(-7))
        {
            traits |= ProgramTraits.New;
        }

        var pathState = context.Paths.Check(data);
        if (pathState == InstallPathState.Missing)
        {
            traits |= ProgramTraits.Broken;
        }

        return new ProgramClassification(traits, pathState);
    }

    private static bool IsSystemPackage(InstalledProgram program)
    {
        if (!program.Data.InstallerType.IsPackage())
        {
            return false;
        }

        var id = program.Id.Value[(program.Id.Value.IndexOf(':') + 1)..];
        return SystemProgramRules.IsSystemPackage(id.StartsWith(ScoopTool.GlobalPrefix, StringComparison.OrdinalIgnoreCase) ? id[ScoopTool.GlobalPrefix.Length..] : id);
    }
}
