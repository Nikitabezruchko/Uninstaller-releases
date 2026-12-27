using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>P-10 safety: the monitor only subscribes and the shell launcher only opens — neither has a way to delete or remove anything.</summary>
public sealed class ObservationContractTests
{
    [Theory]
    [InlineData(typeof(ISystemChangeMonitor))]
    [InlineData(typeof(IShellLauncher))]
    public void Contract_HasNoDeleteOrRemoveMembers(Type contract)
    {
        var names = contract.GetMethods().Select(m => m.Name).ToList();

        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, n => n.StartsWith("Delete", StringComparison.Ordinal) || n.StartsWith("Remove", StringComparison.Ordinal));
    }
}
