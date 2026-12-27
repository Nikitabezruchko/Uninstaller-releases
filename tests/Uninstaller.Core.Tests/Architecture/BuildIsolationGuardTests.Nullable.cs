using System.Text.RegularExpressions;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>
/// review-2 R2-5: AC-8 (a nullable warning fails the build) can be switched off per file by a nullable directive
/// or a pragma. Verified by tester on a copy of the repository: a "disable" nullable directive (any form) or a pragma
/// disabling CS8602 in Core/Platform builds with 0 errors. Read-only access to repository files (S-17).
/// </summary>
public sealed partial class BuildIsolationGuardTests
{
    public static TheoryData<string> AllProjectDirectories { get; } =
        new(SolutionProjects.All.Select(p => Path.GetDirectoryName(p)!.Replace('\\', '/')));

    [Theory]
    [MemberData(nameof(AllProjectDirectories))]
    public void SourceFiles_DoNotDisableNullableContext(string projectDirectory)
    {
        var offenders = NullableOffenders(projectDirectory, NullableContextDisabled());

        Assert.True(offenders.Count == 0, $"Nullable context is disabled (AC-8 bypass) in: {string.Join(", ", offenders)}");
    }

    [Theory]
    [MemberData(nameof(AllProjectDirectories))]
    public void SourceFiles_DoNotSuppressNullableWarnings(string projectDirectory)
    {
        var offenders = NullableOffenders(projectDirectory, NullableWarningSuppression());

        Assert.True(offenders.Count == 0, $"Nullable warnings are suppressed (AC-8 bypass) in: {string.Join(", ", offenders)}");
    }

    [Theory]
    [InlineData("#nullable disable", true)]
    [InlineData("  #nullable   disable warnings", true)]
    [InlineData("#nullable disable annotations", true)]
    [InlineData("#nullable restore", false)]
    [InlineData("#nullable enable", false)]
    [InlineData("// see #nullable docs", false)]
    public void NullableContextRule_MatchesDirectiveForms(string line, bool expected)
    {
        Assert.Equal(expected, NullableContextDisabled().IsMatch(line));
    }

    [Theory]
    [InlineData("#pragma warning disable CS8602", true)]
    [InlineData("#pragma warning disable IDE0005, CS8618 // reason", true)]
    [InlineData("#pragma warning disable nullable", true)]
    [InlineData("#pragma warning disable", true)]
    [InlineData("#pragma warning disable // everything", true)]
    // Split so that this file does not match its own guard.
    [InlineData("[SuppressMessage(\"Compiler\", \"CS86" + "02\")]", true)]
    [InlineData("#pragma warning disable CA1822", false)]
    [InlineData("#pragma warning restore CS8602", false)]
    public void NullableSuppressionRule_MatchesSuppressionForms(string line, bool expected)
    {
        Assert.Equal(expected, NullableWarningSuppression().IsMatch(line));
    }

    private static List<string> NullableOffenders(string projectDirectory, Regex rule) =>
        SourceFiles(RepositoryLayout.Combine(projectDirectory), "*.cs")
            .Where(path => rule.IsMatch(File.ReadAllText(path)))
            .ToList();

    [GeneratedRegex(@"^[ \t]*#nullable[ \t]+disable\b", RegexOptions.Multiline)]
    private static partial Regex NullableContextDisabled();

    [GeneratedRegex(@"(^[ \t]*#pragma[ \t]+warning[ \t]+disable[ \t]*(//[^\r\n]*)?\r?$)|(^[ \t]*#pragma[ \t]+warning[ \t]+disable\b[^\r\n/]*\b(CS86\d\d|nullable)\b)|((Unconditional)?SuppressMessage[^\r\n]*CS86\d\d)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex NullableWarningSuppression();
}
