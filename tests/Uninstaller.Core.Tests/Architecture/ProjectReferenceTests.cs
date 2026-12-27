namespace Uninstaller.Core.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class ProjectReferenceTests
{
    [Theory]
    [InlineData(SolutionProjects.Core, new string[0])]
    [InlineData(SolutionProjects.ProcessHelper, new string[0])]
    [InlineData(SolutionProjects.Platform, new[] { "Uninstaller.Core.csproj" })]
    [InlineData(SolutionProjects.App, new[] { "Uninstaller.Core.csproj", "Uninstaller.Platform.csproj" })]
    [InlineData(SolutionProjects.Testing, new[] { "Uninstaller.Core.csproj" })]
    [InlineData(SolutionProjects.CoreTests, new[] { "Uninstaller.Core.csproj", "Uninstaller.Testing.csproj" })]
    [InlineData(SolutionProjects.PlatformIntegrationTests,
        new[] { "Uninstaller.Core.csproj", "Uninstaller.Platform.csproj", "Uninstaller.Testing.csproj", "Uninstaller.ProcessHelper.csproj" })]
    [InlineData(SolutionProjects.AppTests,
        new[] { "Uninstaller.App.csproj", "Uninstaller.Core.csproj", "Uninstaller.Testing.csproj" })]
    public void Project_ReferencesExactlyAllowedProjects(string project, string[] allowedReferences)
    {
        var document = SolutionProjects.Load(project);

        var references = SolutionProjects.Items(document, "ProjectReference")
            .Select(e => SolutionProjects.Attr(e, "Include") ?? string.Empty)
            .Select(include => include.Replace('\\', '/').Split('/')[^1])
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(allowedReferences.Order(StringComparer.Ordinal), references);
    }

    [Fact]
    public void Core_PackageReferences_AreOnlyLoggingAbstractions()
    {
        var document = SolutionProjects.Load(SolutionProjects.Core);

        var packages = SolutionProjects.Items(document, "PackageReference")
            .Select(e => SolutionProjects.Attr(e, "Include"))
            .ToList();

        Assert.All(packages, p => Assert.Equal("Microsoft.Extensions.Logging.Abstractions", p));
    }
}
