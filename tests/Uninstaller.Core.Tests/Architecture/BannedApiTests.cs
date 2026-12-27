using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class BannedApiTests
{
    [Theory]
    [InlineData("T:System.IO.File")]
    [InlineData("T:System.IO.Directory")]
    [InlineData("T:System.IO.FileInfo")]
    [InlineData("T:System.IO.DirectoryInfo")]
    [InlineData("T:System.IO.FileStream")]
    [InlineData("T:System.IO.FileSystemWatcher")]
    [InlineData("T:System.IO.DriveInfo")]
    [InlineData("M:System.IO.Path.GetTempPath")]
    [InlineData("M:System.IO.Path.GetTempFileName")]
    [InlineData("T:System.Diagnostics.Process")]
    [InlineData("N:Microsoft.Win32")]
    [InlineData("T:Microsoft.Win32.Registry")]
    [InlineData("T:Microsoft.Win32.RegistryKey")]
    [InlineData("M:System.Environment.GetFolderPath(System.Environment.SpecialFolder)")]
    [InlineData("M:System.Environment.GetFolderPath(System.Environment.SpecialFolder,System.Environment.SpecialFolderOption)")]
    [InlineData("M:System.Environment.ExpandEnvironmentVariables(System.String)")]
    [InlineData("M:System.Environment.GetEnvironmentVariable(System.String)")]
    [InlineData("M:System.Environment.GetEnvironmentVariable(System.String,System.EnvironmentVariableTarget)")]
    [InlineData("P:System.DateTime.Now")]
    [InlineData("P:System.DateTime.UtcNow")]
    [InlineData("P:System.DateTimeOffset.Now")]
    [InlineData("P:System.DateTimeOffset.UtcNow")]
    public void BannedSymbols_ContainsRequiredList(string symbolId)
    {
        var ids = File.ReadAllLines(RepositoryLayout.Combine("BannedSymbols.txt"))
            .Select(line => line.Split(';', 2)[0].Trim())
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains(symbolId, ids);
    }

    [Theory]
    [InlineData(SolutionProjects.Core)]
    [InlineData(SolutionProjects.Testing)]
    public void BannedSymbols_IsAppliedTo(string project)
    {
        var properties = SolutionProjects.LoadProperties(project);

        Assert.Contains(properties, p => p.Name.LocalName == "BanSystemApis" && p.Value.Trim() == "true");
    }

    [Fact]
    public void DirectoryBuildTargets_WiresAnalyzer()
    {
        var targets = SolutionProjects.Load("Directory.Build.targets");

        var groups = SolutionProjects.Items(targets, "ItemGroup")
            .Where(g => (SolutionProjects.Attr(g, "Condition") ?? string.Empty).Contains("BanSystemApis", StringComparison.Ordinal))
            .ToList();
        var items = groups.SelectMany(g => g.Elements()).ToList();

        Assert.Contains(items, e =>
            e.Name.LocalName == "PackageReference"
            && SolutionProjects.Attr(e, "Include") == "Microsoft.CodeAnalysis.BannedApiAnalyzers"
            && string.Equals(SolutionProjects.Attr(e, "PrivateAssets"), "all", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, e =>
            e.Name.LocalName == "AdditionalFiles"
            && (SolutionProjects.Attr(e, "Include") ?? string.Empty).EndsWith("BannedSymbols.txt", StringComparison.Ordinal));
    }
}
