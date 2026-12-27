using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;

namespace Uninstaller.App.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class AssemblyPlatformTests
{
    [Theory]
    [InlineData("Uninstaller.Core")]
    [InlineData("Uninstaller.Platform")]
    [InlineData("Uninstaller.App")]
    public void Assembly_IsX64(string assemblyName)
    {
        var assembly = Assembly.Load(new AssemblyName(assemblyName));

        // Read-only access to the build output of this test run (S-17 allows it).
        using var stream = File.OpenRead(assembly.Location);
        using var reader = new PEReader(stream);

        Assert.Equal(Machine.Amd64, reader.PEHeaders.CoffHeader.Machine);
    }
}
