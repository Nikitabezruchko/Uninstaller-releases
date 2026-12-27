namespace Uninstaller.Core.Tests;

/// <summary>
/// Timing tests (BUG-M2-02): one collection that never runs in parallel with anything else of this assembly, so the limits are measured
/// without the noise of other tests. Limits are NOT scaled. Run on their own: see docs/milestones/M-2/dev-notes.md.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PerformanceCollection
{
    public const string Name = "Performance";
}
