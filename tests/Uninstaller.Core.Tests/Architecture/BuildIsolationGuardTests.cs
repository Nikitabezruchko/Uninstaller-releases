using System.Text.RegularExpressions;
using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>
/// Guards against silently switching off the build-time protections (review-1 R1-1, R1-2, R1-3).
/// Read-only access to repository files (S-17).
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class BuildIsolationGuardTests
{
    private static readonly string[] SharedBuildFiles = ["tests/Directory.Build.props", "Directory.Build.targets"];

    private static readonly string[] ProtectedProperties =
        ["Nullable", "TreatWarningsAsErrors", "PlatformTarget", "WarningsNotAsErrors"];

    private static readonly string[] ExcludedDirectories = ["bin", "obj", ".git", ".vs", "TestResults", "node_modules"];

    public static TheoryData<string> AllBuildFiles { get; } =
        new([.. SolutionProjects.All, "Directory.Build.props", .. SharedBuildFiles]);

    // R1-1: Directory.Build.targets is imported after the .csproj and may override settings for every project.
    [Theory]
    [MemberData(nameof(SharedBuildFilesData))]
    public void SharedBuildFiles_DoNotOverrideProtectedSettings(string file)
    {
        var properties = SolutionProjects.LoadProperties(file);

        Assert.DoesNotContain(properties, p => ProtectedProperties.Contains(p.Name.LocalName, StringComparer.Ordinal));
    }

    public static TheoryData<string> SharedBuildFilesData { get; } = new(SharedBuildFiles);

    // R1-1: <NoWarn>RS0030</NoWarn> or <NoWarn>CS8602</NoWarn> silently disables FR-6 / AC-8.
    [Theory]
    [MemberData(nameof(AllBuildFiles))]
    public void BuildFiles_DoNotSilenceBannedApiOrNullableDiagnostics(string file)
    {
        var silencing = SolutionProjects.Load(file).Descendants()
            .Where(e => e.Name.LocalName is "NoWarn" or "WarningsNotAsErrors" || e.Attribute("NoWarn") is not null)
            .Select(e => (string?)e.Attribute("NoWarn") ?? e.Value)
            .Where(value => ProtectedDiagnostic().IsMatch(value))
            .ToList();

        Assert.True(silencing.Count == 0, $"'{file}' silences protected diagnostics: {string.Join(" | ", silencing)}");
    }

    // R1-2: #pragma / SuppressMessage around a banned call compiles with 0 errors (verified by tester and reviewer).
    [Theory]
    [InlineData("src/Uninstaller.Core")]
    [InlineData("tests/Uninstaller.Testing")]
    public void IsolatedProjects_DoNotSuppressBannedApiDiagnostics(string projectDirectory)
    {
        var offenders = SourceFiles(RepositoryLayout.Combine(projectDirectory), "*.cs")
            .Where(path => Rs0030Suppression().IsMatch(File.ReadAllText(path)))
            .ToList();

        Assert.True(offenders.Count == 0, $"RS0030 is suppressed in: {string.Join(", ", offenders)}");
    }

    // R1-2: dotnet_diagnostic.RS0030.severity = none in any editorconfig/globalconfig of the repository.
    [Fact]
    public void AnalyzerConfigs_DoNotLowerBannedApiOrNullableSeverity()
    {
        var configs = SourceFiles(RepositoryLayout.Root, "*.editorconfig")
            .Concat(SourceFiles(RepositoryLayout.Root, "*.globalconfig"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var offenders = configs
            .SelectMany(path => File.ReadAllLines(path).Select(line => (path, line)))
            .Where(x => ConfigSeverity().IsMatch(x.line))
            .Select(x => $"{x.path}: {x.line.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
    }

    // R1-3: a ProjectReference in a shared file would leak into Core and break FR-3 unnoticed.
    [Theory]
    [MemberData(nameof(AllSharedFiles))]
    public void SharedBuildFiles_HaveNoProjectReferences(string file)
    {
        Assert.Empty(SolutionProjects.Items(SolutionProjects.Load(file), "ProjectReference"));
    }

    // R1-3: FR-4 — an unconditional PackageReference in a shared file would reach Core; only the analyzer is allowed.
    [Theory]
    [MemberData(nameof(AllSharedFiles))]
    public void SharedBuildFiles_AddOnlyTheConditionalAnalyzerPackage(string file)
    {
        foreach (var reference in SolutionProjects.Items(SolutionProjects.Load(file), "PackageReference"))
        {
            var include = SolutionProjects.Attr(reference, "Include");
            var condition = string.Join(" ", reference.AncestorsAndSelf()
                .Select(e => SolutionProjects.Attr(e, "Condition") ?? string.Empty));

            Assert.Equal("Microsoft.CodeAnalysis.BannedApiAnalyzers", include);
            Assert.Contains("BanSystemApis", condition, StringComparison.Ordinal);
            Assert.Equal("all", SolutionProjects.Attr(reference, "PrivateAssets"), ignoreCase: true);
        }
    }

    public static TheoryData<string> AllSharedFiles { get; } = new(["Directory.Build.props", .. SharedBuildFiles]);

    // tests/Directory.Build.props must import the root props, otherwise test projects lose Nullable/TWAE/x64.
    [Fact]
    public void TestsDirectoryBuildProps_ImportsRootProps()
    {
        var import = Assert.Single(SolutionProjects.Items(SolutionProjects.Load("tests/Directory.Build.props"), "Import"));

        var project = SolutionProjects.Attr(import, "Project") ?? string.Empty;
        Assert.Contains("GetPathOfFileAbove", project, StringComparison.Ordinal);
        Assert.Contains("Directory.Build.props", project, StringComparison.Ordinal);
        Assert.Null(SolutionProjects.Attr(import, "Condition"));
    }

    // RS0030 must stay an error even if TreatWarningsAsErrors is ever relaxed.
    [Fact]
    public void DirectoryBuildTargets_PromotesBannedApiDiagnosticsToErrors()
    {
        var targets = SolutionProjects.Load("Directory.Build.targets");

        var warningsAsErrors = targets.Descendants()
            .Where(e => e.Name.LocalName == "WarningsAsErrors")
            .Where(e => (e.Parent is XElement group ? SolutionProjects.Attr(group, "Condition") : null)?
                .Contains("BanSystemApis", StringComparison.Ordinal) == true)
            .Select(e => e.Value)
            .ToList();

        Assert.Contains(warningsAsErrors, v => v.Contains("RS0030", StringComparison.Ordinal));
    }

    private static List<string> SourceFiles(string root, string pattern)
    {
        var result = new List<string>();
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            result.AddRange(Directory.EnumerateFiles(directory, pattern));
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!ExcludedDirectories.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                {
                    pending.Push(child);
                }
            }
        }

        return result;
    }

    [GeneratedRegex(@"\b(RS003[015]|CS86\d\d|nullable)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProtectedDiagnostic();

    // A bare "#pragma warning disable" (no ids) disables RS0030 as well.
    [GeneratedRegex(@"(#pragma\s+warning\s+disable\s*(//[^\r\n]*)?(\r?\n|$))|(#pragma\s+warning\s+disable[^\r\n]*RS0030)|(SuppressMessage[^\r\n]*RS0030)|(UnconditionalSuppressMessage[^\r\n]*RS0030)")]
    private static partial Regex Rs0030Suppression();

    [GeneratedRegex(@"^\s*dotnet_(diagnostic\.(RS003[015]|CS86\d\d)\.severity|analyzer_diagnostic\.(category-ApiDesign\.)?severity)\s*=\s*(none|silent|suggestion)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ConfigSeverity();
}
