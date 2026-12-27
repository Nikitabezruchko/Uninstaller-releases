using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class SolutionStructureTests
{
    [Fact]
    public void Solution_ContainsExactlyExpectedProjects()
    {
        var solution = XDocument.Load(RepositoryLayout.SolutionFile);

        var projects = solution.Descendants()
            .Where(e => e.Name.LocalName == "Project")
            .Select(e => ((string?)e.Attribute("Path") ?? string.Empty).Replace('\\', '/'))
            .ToList();

        Assert.Equal(SolutionProjects.All.Order(StringComparer.Ordinal), projects.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(SolutionProjects.Core, "net10.0", false)]
    [InlineData(SolutionProjects.Platform, "net10.0-windows10.0.19041.0", false)]
    [InlineData(SolutionProjects.App, "net10.0-windows10.0.19041.0", true)]
    [InlineData(SolutionProjects.Testing, "net10.0", false)]
    [InlineData(SolutionProjects.ProcessHelper, "net10.0", false)]
    [InlineData(SolutionProjects.CoreTests, "net10.0", false)]
    [InlineData(SolutionProjects.PlatformIntegrationTests, "net10.0-windows10.0.19041.0", false)]
    [InlineData(SolutionProjects.AppTests, "net10.0-windows10.0.19041.0", true)]
    public void Project_HasExpectedTargetFramework(string project, string targetFramework, bool usesWpf)
    {
        var properties = SolutionProjects.LoadProperties(project);

        Assert.Equal([targetFramework], properties.Where(p => p.Name.LocalName == "TargetFramework").Select(p => p.Value.Trim()));
        Assert.DoesNotContain(properties, p => p.Name.LocalName == "TargetFrameworks");

        var useWpf = properties.Where(p => p.Name.LocalName == "UseWPF").Select(p => p.Value.Trim()).ToList();
        if (usesWpf)
        {
            Assert.Equal(["true"], useWpf);
        }
        else
        {
            Assert.Empty(useWpf);
        }
    }
}

/// <summary>Repository-relative paths of the solution projects and project file helpers.</summary>
internal static class SolutionProjects
{
    public const string Core = "src/Uninstaller.Core/Uninstaller.Core.csproj";
    public const string Platform = "src/Uninstaller.Platform/Uninstaller.Platform.csproj";
    public const string App = "src/Uninstaller.App/Uninstaller.App.csproj";
    public const string Testing = "tests/Uninstaller.Testing/Uninstaller.Testing.csproj";
    public const string ProcessHelper = "tests/Uninstaller.ProcessHelper/Uninstaller.ProcessHelper.csproj";
    public const string CoreTests = "tests/Uninstaller.Core.Tests/Uninstaller.Core.Tests.csproj";
    public const string PlatformIntegrationTests = "tests/Uninstaller.Platform.IntegrationTests/Uninstaller.Platform.IntegrationTests.csproj";
    public const string AppTests = "tests/Uninstaller.App.Tests/Uninstaller.App.Tests.csproj";

    public static IReadOnlyList<string> All { get; } =
        [Core, Platform, App, Testing, CoreTests, PlatformIntegrationTests, AppTests, ProcessHelper];

    public static XDocument Load(string relativePath) => XDocument.Load(RepositoryLayout.Combine(relativePath));

    /// <summary>All elements directly inside any PropertyGroup of the file.</summary>
    public static List<XElement> LoadProperties(string relativePath) =>
        Load(relativePath).Descendants()
            .Where(e => e.Parent?.Name.LocalName == "PropertyGroup")
            .ToList();

    public static List<XElement> Items(XDocument document, string itemName) =>
        document.Descendants().Where(e => e.Name.LocalName == itemName).ToList();

    public static string? Attr(XElement element, string name) => (string?)element.Attribute(name);
}
