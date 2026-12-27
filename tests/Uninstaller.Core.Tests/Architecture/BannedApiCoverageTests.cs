using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>
/// Exploratory checks (tester, F-001 round 1): APIs outside the FR-6 list that still let Core/Testing touch the real system.
/// A symbol counts as banned if BannedSymbols.txt has its exact ID, its containing type (T:) or an enclosing namespace (N:,
/// child namespaces included — verified with BannedApiAnalyzers 5.6.0 on Microsoft.Win32.SafeHandles).
/// </summary>
[Trait("Category", "Architecture")]
public sealed class BannedApiCoverageTests
{
    // Destructive: delete files/folders, overwrite files, start processes. All compile in Core and Testing today.
    [Theory]
    [Trait("Bug", "BUG-001-01")]
    [InlineData("M:Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(System.String,Microsoft.VisualBasic.FileIO.DeleteDirectoryOption)")]
    [InlineData("M:Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(System.String)")]
    [InlineData("M:Microsoft.VisualBasic.FileIO.FileSystem.MoveDirectory(System.String,System.String)")]
    [InlineData("M:Microsoft.VisualBasic.FileSystem.Kill(System.String)")]
    [InlineData("M:Microsoft.VisualBasic.FileSystem.RmDir(System.String)")]
    [InlineData("M:Microsoft.VisualBasic.Interaction.Shell(System.String,Microsoft.VisualBasic.AppWinStyle,System.Boolean,System.Int32)")]
    [InlineData("M:System.IO.Compression.ZipFileExtensions.ExtractToDirectory(System.IO.Compression.ZipArchive,System.String,System.Boolean)")]
    [InlineData("M:System.IO.Compression.ZipFileExtensions.ExtractToFile(System.IO.Compression.ZipArchiveEntry,System.String,System.Boolean)")]
    public void DestructiveSystemApi_IsBanned(string symbolId)
    {
        Assert.True(IsCovered(symbolId), $"'{symbolId}' is not banned: Core/Testing can modify the real system without a build error.");
    }

    // Non-destructive leaks of the real environment: time source and file system enumeration.
    [Theory]
    [Trait("Bug", "BUG-001-02")]
    [InlineData("P:System.DateTime.Today")]
    [InlineData("T:System.IO.Enumeration.FileSystemEnumerable`1")]
    [InlineData("T:System.IO.Enumeration.FileSystemEnumerator`1")]
    [InlineData("M:Microsoft.VisualBasic.Interaction.Environ(System.String)")]
    [InlineData("P:Microsoft.VisualBasic.FileIO.SpecialDirectories.MyDocuments")]
    public void EnvironmentLeakApi_IsBanned(string symbolId)
    {
        Assert.True(IsCovered(symbolId), $"'{symbolId}' is not banned: Core/Testing can read the real system or clock.");
    }

    // Self-check of the coverage rules on entries that are banned today.
    [Theory]
    [InlineData("M:System.IO.File.Delete(System.String)", true)]                       // via T:System.IO.File
    [InlineData("M:Microsoft.Win32.Registry.GetValue(System.String,System.String,System.Object)", true)] // via N:
    [InlineData("T:Microsoft.Win32.SafeHandles.SafeFileHandle", true)]                // child namespace via N:
    [InlineData("P:System.DateTime.Now", true)]                                        // exact
    [InlineData("M:System.IO.Path.Combine(System.String,System.String)", false)]       // pure string API stays allowed
    [InlineData("P:System.DateTime.MinValue", false)]
    public void CoverageRule_MatchesAnalyzerSemantics(string symbolId, bool expected)
    {
        Assert.Equal(expected, IsCovered(symbolId));
    }

    private static readonly HashSet<string> Banned = File.ReadAllLines(RepositoryLayout.Combine("BannedSymbols.txt"))
        .Select(line => line.Split(';', 2)[0].Trim())
        .Where(id => id.Length > 0 && !id.StartsWith('#'))
        .ToHashSet(StringComparer.Ordinal);

    private static bool IsCovered(string symbolId)
    {
        if (Banned.Contains(symbolId))
        {
            return true;
        }

        var kind = symbolId[0];
        var name = symbolId[2..];
        var parenthesis = name.IndexOf('(', StringComparison.Ordinal);
        if (parenthesis >= 0)
        {
            name = name[..parenthesis];
        }

        // Members: check the containing type; types: the type itself.
        var typeName = kind == 'T' ? name : name[..name.LastIndexOf('.')];
        if (Banned.Contains("T:" + typeName))
        {
            return true;
        }

        return Banned.Where(id => id.StartsWith("N:", StringComparison.Ordinal))
            .Select(id => id[2..])
            .Any(ns => typeName.StartsWith(ns + ".", StringComparison.Ordinal));
    }
}
