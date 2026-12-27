using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Instance;

namespace Uninstaller.Platform.IntegrationTests.Instance;

/// <summary>
/// F-086 FR-15..FR-17 on real kernel objects (mutex, event) with a unique name per test: the real application's objects are never
/// met, and nothing is written to files or the registry (S-17). Two sessions are checked manually in a VM.
/// </summary>
public sealed class NamedSingleInstanceTests
{
    private static string UniqueSuffix() => "." + Guid.NewGuid().ToString("N");

    [Fact]
    public void FirstAcquire_IsFirst_SecondInTheSameSession_ActivatesTheFirst()
    {
        var suffix = UniqueSuffix();
        using var first = new NamedSingleInstance(suffix);
        using var second = new NamedSingleInstance(suffix);
        using var activated = new ManualResetEventSlim();
        first.ActivationRequested += (_, _) => activated.Set();

        Assert.Equal(SingleInstanceState.First, first.Acquire());
        Assert.Equal(SingleInstanceState.ActivatedExisting, second.Acquire());

        Assert.True(activated.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "the first instance must be asked to come to the front");
    }

    [Fact]
    public void AfterTheFirstInstanceIsGone_TheNextOneIsFirstAgain_FR17()
    {
        var suffix = UniqueSuffix();
        var first = new NamedSingleInstance(suffix);
        Assert.Equal(SingleInstanceState.First, first.Acquire());
        first.Dispose(); // the kernel objects go away with the owner, as they do when the process is killed

        using var next = new NamedSingleInstance(suffix);

        Assert.Equal(SingleInstanceState.First, next.Acquire());
    }

    [Fact]
    public void DifferentNames_DoNotInterfere()
    {
        using var a = new NamedSingleInstance(UniqueSuffix());
        using var b = new NamedSingleInstance(UniqueSuffix());

        Assert.Equal(SingleInstanceState.First, a.Acquire());
        Assert.Equal(SingleInstanceState.First, b.Acquire());
    }
}
