using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Uninstaller.App.Tests.Architecture;

/// <summary>
/// Checks the built apphost Uninstaller.App.exe (copied into this test's output): the manifest is really embedded
/// (AC-10, not only present in app.manifest), the exe is AMD64 and a GUI program. Read-only access to build output (S-17).
/// </summary>
[Trait("Category", "Architecture")]
public sealed class AppExecutableTests
{
    private static string ExePath => Path.Combine(AppContext.BaseDirectory, "Uninstaller.App.exe");

    [Theory]
    [InlineData("requireAdministrator")]
    [InlineData("<longPathAware")]
    [InlineData("PerMonitorV2")]
    [InlineData("{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}")]
    public void Executable_EmbedsManifestSetting(string fragment)
    {
        Assert.True(File.Exists(ExePath), $"Apphost not found at '{ExePath}'.");

        var content = Encoding.UTF8.GetString(File.ReadAllBytes(ExePath));

        Assert.Contains(fragment, content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Executable_IsX64GuiApplication()
    {
        using var stream = File.OpenRead(ExePath);
        using var reader = new PEReader(stream);

        Assert.Equal(Machine.Amd64, reader.PEHeaders.CoffHeader.Machine);
        Assert.Equal(Subsystem.WindowsGui, reader.PEHeaders.PEHeader!.Subsystem);
    }

    [Theory]
    [InlineData("Uninstaller.Testing")]
    [InlineData("Uninstaller.App.Tests")]
    public void SupportingAssembly_IsX64(string assemblyName)
    {
        // Test projects get PlatformTarget only through tests/Directory.Build.props -> root Directory.Build.props.
        using var stream = File.OpenRead(Assembly.Load(new AssemblyName(assemblyName)).Location);
        using var reader = new PEReader(stream);

        Assert.Equal(Machine.Amd64, reader.PEHeaders.CoffHeader.Machine);
    }

    [Fact]
    public void Testing_ReferencesNoSystemAccessLibraries()
    {
        var references = Assembly.Load(new AssemblyName("Uninstaller.Testing")).GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToList();

        Assert.All(references, name => Assert.True(
            // Logging.Abstractions: interfaces only, already a dependency of Core; needed by ListLogger (P-02 design §6).
            name is "System" or "netstandard" or "mscorlib" or "Uninstaller.Core" or "Microsoft.Extensions.TimeProvider.Testing"
                or "Microsoft.Extensions.Logging.Abstractions"
            || name.StartsWith("System.", StringComparison.Ordinal),
            $"Uninstaller.Testing references '{name}' (S-17: fakes must not depend on system-access libraries)."));
    }
}
