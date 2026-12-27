using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests.Architecture;

/// <summary>
/// F-003 AC-24 (FR-17): path-based mutating APIs are caught by the Platform build. The build itself fails on a banned API
/// (BannedApiAnalyzers for managed symbols, target CheckBannedNativeApis for P/Invoke names); these tests guard the wiring and
/// the lists, and check the compiled assembly as a second line.
/// </summary>
public sealed class PlatformBannedApiTests
{
    private static readonly string PlatformDirectory = Path.Combine(RepositoryRoot(), "src", "Uninstaller.Platform");

    [Fact]
    public void PlatformCsproj_WiresAnalyzerSymbolListAndNativeCheck()
    {
        var project = XDocument.Load(Path.Combine(PlatformDirectory, "Uninstaller.Platform.csproj"));
        var elements = project.Descendants().ToList();

        Assert.Contains(elements, e => e.Name.LocalName == "PackageReference"
            && (string?)e.Attribute("Include") == "Microsoft.CodeAnalysis.BannedApiAnalyzers");
        Assert.Contains(elements, e => e.Name.LocalName == "AdditionalFiles"
            && (string?)e.Attribute("Include") == "BannedSymbols.Platform.txt");
        Assert.Contains(elements, e => e.Name.LocalName == "WarningsAsErrors" && e.Value.Contains("RS0030", StringComparison.Ordinal));
        var target = Assert.Single(elements, e => e.Name.LocalName == "Target" && (string?)e.Attribute("Name") == "CheckBannedNativeApis");
        Assert.Equal("CoreCompile", (string?)target.Attribute("BeforeTargets"));
        Assert.Contains("BannedNativeApis.txt", target.ToString(), StringComparison.Ordinal);
        Assert.Contains(target.Descendants(), e => e.Name.LocalName == "Error");
    }

    [Fact]
    public void BannedSymbols_CoverEveryManagedApiOfFr17()
    {
        var symbols = File.ReadAllLines(Path.Combine(PlatformDirectory, "BannedSymbols.Platform.txt"))
            .Select(line => line.Split(';')[0].Trim())
            .ToHashSet(StringComparer.Ordinal);

        // Whole types: every member (mutating ones included) is banned; RegistryKey covers DeleteSubKeyTree / DeleteSubKey.
        Assert.Subset(
            symbols,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "T:System.IO.File",
                "T:System.IO.Directory",
                "T:System.IO.FileInfo",
                "T:System.IO.DirectoryInfo",
                "T:Microsoft.Win32.RegistryKey",
                "T:Microsoft.Win32.Registry",
            });
    }

    [Fact]
    public void BannedNativeApis_CoverEveryNativeApiOfFr17()
    {
        var names = BannedNativeNames();

        Assert.Subset(
            names,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "DeleteFileW", "RemoveDirectoryW", "MoveFileExW", "SetFileAttributesW", "CreateDirectoryW", "SetNamedSecurityInfoW",
                "RegDeleteTreeW", "RegDeleteKeyExW",
            });
    }

    /// <summary>Every P/Invoke of the compiled Platform (LibraryImport stubs included): no banned entry point (W/A ignored).</summary>
    [Fact]
    public void PlatformAssembly_NoPInvokeToBannedEntryPoint()
    {
        var banned = BannedNativeNames().Select(StripCharsetSuffix).ToHashSet(StringComparer.OrdinalIgnoreCase);
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        var entryPoints = typeof(WindowsFileSystem).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(all))
            .Select(m => (Method: m, Import: m.GetCustomAttribute<DllImportAttribute>()))
            .Where(x => x.Import is not null)
            .Select(x => (x.Method, EntryPoint: x.Import!.EntryPoint ?? x.Method.Name))
            .ToList();

        Assert.NotEmpty(entryPoints);
        Assert.Contains(entryPoints, x => x.EntryPoint == "NtCreateFile");
        // ADR-014: the single exception is the one delayed-rename import of PendingFileRenameNative (and nothing else may use that entry point).
        var exception = entryPoints.Where(x => x.EntryPoint == "MoveFileExW").ToList();
        Assert.Equal(typeof(WindowsFileSystem).Assembly.GetType("Uninstaller.Platform.Interop.PendingFileRenameNative"), Assert.Single(exception).Method.DeclaringType);
        var offenders = entryPoints.Where(x => x.EntryPoint != "MoveFileExW" && banned.Contains(StripCharsetSuffix(x.EntryPoint))).Select(x => $"{x.Method.DeclaringType}.{x.Method.Name} → {x.EntryPoint}");
        Assert.Empty(offenders);
    }

    private static HashSet<string> BannedNativeNames() =>
        File.ReadAllLines(Path.Combine(PlatformDirectory, "BannedNativeApis.txt"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.Ordinal);

    private static string StripCharsetSuffix(string name) => name.Length > 1 && name[^1] is 'W' or 'A' ? name[..^1] : name;

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Uninstaller.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (Uninstaller.slnx) not found.");
    }
}
