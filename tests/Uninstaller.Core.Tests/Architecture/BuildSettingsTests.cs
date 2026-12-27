using System.Xml.Linq;

namespace Uninstaller.Core.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class BuildSettingsTests
{
    private static readonly string[] SharedBuildFiles =
        ["Directory.Build.props", "tests/Directory.Build.props", "Directory.Build.targets"];

    public static TheoryData<string> Projects { get; } = new(SolutionProjects.All);

    [Fact]
    public void DirectoryBuildProps_SetsSharedSettings()
    {
        var properties = SolutionProjects.LoadProperties("Directory.Build.props");

        Assert.Equal("enable", SingleValue(properties, "Nullable"));
        Assert.Equal("true", SingleValue(properties, "TreatWarningsAsErrors"));
        Assert.Equal("x64", SingleValue(properties, "PlatformTarget"));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Projects_DoNotOverrideSharedSettings(string project)
    {
        string[] forbidden = ["Nullable", "TreatWarningsAsErrors", "PlatformTarget", "WarningsNotAsErrors"];

        var properties = SolutionProjects.LoadProperties(project);

        Assert.DoesNotContain(properties, p => forbidden.Contains(p.Name.LocalName, StringComparer.Ordinal));
    }

    [Fact]
    public void PackageReferences_HaveNoVersion()
    {
        var files = SolutionProjects.All.Concat(SharedBuildFiles);

        foreach (var file in files)
        {
            foreach (var reference in SolutionProjects.Items(SolutionProjects.Load(file), "PackageReference"))
            {
                var include = SolutionProjects.Attr(reference, "Include") ?? SolutionProjects.Attr(reference, "Update");
                Assert.True(
                    !HasMetadata(reference, "Version") && !HasMetadata(reference, "VersionOverride"),
                    $"PackageReference '{include}' in '{file}' specifies a version; use Directory.Packages.props.");
            }
        }
    }

    [Fact]
    public void AllPackages_HaveCentralVersion()
    {
        var central = SolutionProjects.Load("Directory.Packages.props");
        Assert.Equal("true", SingleValue(SolutionProjects.LoadProperties("Directory.Packages.props"), "ManagePackageVersionsCentrally"));

        var versions = SolutionProjects.Items(central, "PackageVersion")
            .Where(e => !string.IsNullOrWhiteSpace(SolutionProjects.Attr(e, "Version")))
            .Select(e => SolutionProjects.Attr(e, "Include"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var referenced = SolutionProjects.All.Concat(SharedBuildFiles)
            .SelectMany(file => SolutionProjects.Items(SolutionProjects.Load(file), "PackageReference"))
            .Select(e => SolutionProjects.Attr(e, "Include"))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(referenced);
        Assert.All(referenced, package => Assert.Contains(package, versions));
    }

    private static string? SingleValue(IEnumerable<XElement> properties, string name) =>
        properties.SingleOrDefault(p => p.Name.LocalName == name)?.Value.Trim();

    private static bool HasMetadata(XElement item, string name) =>
        item.Attribute(name) is not null || item.Elements().Any(e => e.Name.LocalName == name);
}
