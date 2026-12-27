namespace Uninstaller.Core.Programs;

/// <summary>
/// Stable program id (F-017 FR-2 builds canonical values). Ordinal equality: two ids differing only in case are DIFFERENT programs
/// (never conflate a foreign program with a target). Non-empty, non-whitespace. Immutable.
/// </summary>
public sealed record ProgramId
{
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty or whitespace.</exception>
    public ProgramId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}
