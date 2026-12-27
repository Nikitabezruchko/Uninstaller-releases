using System.Text.Json;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>FR-8, FR-11 and toolchain pinning (ADR-008), read from repository files.</summary>
[Trait("Category", "Architecture")]
public sealed class ProjectConventionsTests
{
    [Fact]
    public void App_ReferencesWpfUiMvvmAndDependencyInjection()
    {
        var packages = PackagesOf(SolutionProjects.App);

        Assert.Contains("WPF-UI", packages);
        Assert.Contains("CommunityToolkit.Mvvm", packages);
        Assert.Contains("Microsoft.Extensions.DependencyInjection", packages);
    }

    [Fact]
    public void App_IsWindowsExecutable()
    {
        var properties = SolutionProjects.LoadProperties(SolutionProjects.App);

        Assert.Equal(["WinExe"], properties.Where(p => p.Name.LocalName == "OutputType").Select(p => p.Value.Trim()));
    }

    [Theory]
    [InlineData(SolutionProjects.CoreTests)]
    [InlineData(SolutionProjects.PlatformIntegrationTests)]
    [InlineData(SolutionProjects.AppTests)]
    public void TestProject_UsesXunitAndNSubstitute(string project)
    {
        var packages = PackagesOf(project);

        Assert.Contains("xunit.v3", packages);
        Assert.Contains("NSubstitute", packages);
        Assert.Equal(["Exe"], SolutionProjects.LoadProperties(project)
            .Where(p => p.Name.LocalName == "OutputType").Select(p => p.Value.Trim()));
    }

    [Fact]
    public void Testing_IsLibraryWithoutTestFramework()
    {
        var packages = PackagesOf(SolutionProjects.Testing);

        Assert.DoesNotContain(packages, p => p.StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(SolutionProjects.LoadProperties(SolutionProjects.Testing), p => p.Name.LocalName == "OutputType");
        Assert.Contains("Microsoft.Extensions.TimeProvider.Testing", packages);
    }

    [Theory]
    [InlineData(SolutionProjects.Core)]
    [InlineData(SolutionProjects.Platform)]
    [InlineData(SolutionProjects.App)]
    [InlineData(SolutionProjects.Testing)]
    public void ProductionAndFakeProjects_DoNotReferenceTestFrameworks(string project)
    {
        string[] forbidden = ["xunit", "NSubstitute", "Moq", "Microsoft.NET.Test.Sdk"];

        Assert.DoesNotContain(PackagesOf(project),
            p => forbidden.Any(f => p.StartsWith(f, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void GlobalJson_PinsDotNet10SdkAndTestingPlatform()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(RepositoryLayout.Combine("global.json")));

        var version = json.RootElement.GetProperty("sdk").GetProperty("version").GetString();
        Assert.StartsWith("10.", version, StringComparison.Ordinal);
        Assert.Equal("Microsoft.Testing.Platform", json.RootElement.GetProperty("test").GetProperty("runner").GetString());
    }

    [Fact]
    public void Solution_ListsSharedBuildFiles()
    {
        var files = SolutionProjects.Load("Uninstaller.slnx").Descendants()
            .Where(e => e.Name.LocalName == "File")
            .Select(e => SolutionProjects.Attr(e, "Path"))
            .ToList();

        Assert.Contains("BannedSymbols.txt", files);
        Assert.Contains("Directory.Build.props", files);
        Assert.Contains("Directory.Build.targets", files);
        Assert.Contains("Directory.Packages.props", files);
    }

    [Fact]
    public void BannedSymbols_HasNoDuplicatesAndEveryLineIsWellFormed()
    {
        var lines = File.ReadAllLines(RepositoryLayout.Combine("BannedSymbols.txt"))
            .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .ToList();

        Assert.All(lines, line => Assert.Matches(@"^[TMPNFE]:[^;\s]+;\S.*$", line));
        var ids = lines.Select(l => l.Split(';', 2)[0]).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    private static List<string> PackagesOf(string project) =>
        SolutionProjects.Items(SolutionProjects.Load(project), "PackageReference")
            .Select(e => SolutionProjects.Attr(e, "Include"))
            .OfType<string>()
            .ToList();
}
