namespace Uninstaller.App.Tests;

/// <summary>Timing tests (BUG-M2-02): never run in parallel with anything else of this assembly. Limits are not scaled.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PerformanceCollection
{
    public const string Name = "Performance";
}
