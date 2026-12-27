namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>Tests of one collection run one after another: the registry performance limit (NFR-1, 500 ms) must not be measured while
/// the watcher tests create keys, wait for notifications and churn the thread pool (P-10).</summary>
[CollectionDefinition(Name, DisableParallelization = true)] // runs alone (BUG-M2-02): after the parallel collections, never next to anything
public sealed class RegistryLoadCollection
{
    public const string Name = "RegistryLoad";
}
