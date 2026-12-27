using System.Reflection;

namespace Uninstaller.App.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class AssemblyReferenceTests
{
    [Fact]
    public void Platform_DoesNotReferenceApp()
    {
        Assert.DoesNotContain("Uninstaller.App", ReferencesOf("Uninstaller.Platform"));
    }

    [Fact]
    public void Testing_DoesNotReferencePlatformOrApp()
    {
        var references = ReferencesOf("Uninstaller.Testing");

        Assert.DoesNotContain("Uninstaller.Platform", references);
        Assert.DoesNotContain("Uninstaller.App", references);
    }

    [Fact]
    public void Core_DoesNotReferenceSolutionProjects()
    {
        Assert.DoesNotContain(ReferencesOf("Uninstaller.Core"), name => name.StartsWith("Uninstaller.", StringComparison.Ordinal));
    }

    private static List<string> ReferencesOf(string assemblyName) =>
        Assembly.Load(new AssemblyName(assemblyName))
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();
}
