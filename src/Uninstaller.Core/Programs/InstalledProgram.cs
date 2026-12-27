using System.Collections.Immutable;

namespace Uninstaller.Core.Programs;

/// <summary>A program in the catalog. Equality compares <see cref="LinkedKeys"/> element by element (as a value).</summary>
public sealed record InstalledProgram(
    ProgramId Id,
    string DisplayName,
    string SourceId,
    ProgramData Data,
    ImmutableArray<string> LinkedKeys,
    ProgramTraits Traits,
    InstallPathState PathState)
{
    /// <summary>
    /// Data of every source record before merging, in priority order (P-07/P-08 safety O-2): F-027 takes anchors and foreign roots
    /// from ALL registrations, not only from the merged <see cref="Data"/>. Enricher patches do not touch it. Part of equality.
    /// </summary>
    public ImmutableArray<ProgramData> Registrations { get; init; } = [Data];

    /// <summary>A game launcher: known to a provider or recognized by its signs.</summary>
    public bool IsLauncher => Data.LauncherRole == LauncherRole.Launcher || (Traits & ProgramTraits.Launcher) != 0;

    public bool Equals(InstalledProgram? other) =>
        other is not null
        && Id == other.Id
        && DisplayName == other.DisplayName
        && SourceId == other.SourceId
        && Data == other.Data
        && LinkedKeys.AsSpan().SequenceEqual(other.LinkedKeys.AsSpan())
        && Registrations.AsSpan().SequenceEqual(other.Registrations.AsSpan())
        && Traits == other.Traits
        && PathState == other.PathState;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(DisplayName);
        hash.Add(SourceId);
        hash.Add(Data);
        foreach (var key in LinkedKeys)
        {
            hash.Add(key);
        }

        foreach (var registration in Registrations)
        {
            hash.Add(registration);
        }

        hash.Add(Traits);
        hash.Add(PathState);
        return hash.ToHashCode();
    }
}
