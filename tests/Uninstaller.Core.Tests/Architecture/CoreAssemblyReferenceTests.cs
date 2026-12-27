using System.Reflection;

namespace Uninstaller.Core.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class CoreAssemblyReferenceTests
{
    private static readonly string[] ForbiddenExact =
    [
        "PresentationFramework", "PresentationCore", "WindowsBase", "System.Xaml",
        "Microsoft.Win32.Registry", "System.Diagnostics.Process",
    ];

    private static readonly string[] ForbiddenPrefixes = ["Uninstaller.", "System.Windows", "Wpf.Ui"];

    [Fact]
    public void Core_ReferencesOnlyBclAndLoggingAbstractions()
    {
        var references = Assembly.Load(new AssemblyName("Uninstaller.Core"))
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        Assert.All(references, name =>
        {
            Assert.True(IsAllowed(name), $"Core references a non-BCL assembly '{name}'.");
            Assert.DoesNotContain(name, ForbiddenExact);
            Assert.False(
                ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)),
                $"Core references a forbidden assembly '{name}'.");
        });
    }

    private static bool IsAllowed(string name) =>
        name is "System" or "netstandard" or "mscorlib" or "Microsoft.Extensions.Logging.Abstractions"
        || name.StartsWith("System.", StringComparison.Ordinal);
}
