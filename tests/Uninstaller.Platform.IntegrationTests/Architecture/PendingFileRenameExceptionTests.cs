using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.IntegrationTests.Architecture;

/// <summary>ADR-014: the single narrowing of the F-003 FR-17 ban. The real request is never made here (S-17): the native call is replaced.</summary>
public sealed class PendingFileRenameExceptionTests
{
    private static readonly string PlatformDirectory = Path.Combine(RepositoryRoot(), "src", "Uninstaller.Platform");

    [Fact]
    public void AllowedNativeApiExceptions_AreExactlyTheApproved()
    {
        var lines = File.ReadAllLines(Path.Combine(PlatformDirectory, "AllowedNativeApiExceptions.txt"))
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

        Assert.Equal(["MoveFileExW;Interop/PendingFileRenameNative.cs"], lines);
        // The ban list itself is untouched: both spellings stay banned for the whole of Platform.
        var banned = File.ReadAllLines(Path.Combine(PlatformDirectory, "BannedNativeApis.txt")).Select(l => l.Trim()).ToHashSet();
        Assert.Contains("MoveFileExW", banned);
        Assert.Contains("MoveFileExA", banned);
    }

    [Fact]
    public void OnlyTheListedFile_DeclaresTheImport_WithOneFlag()
    {
        var sources = Directory.EnumerateFiles(PlatformDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains(@"\obj\", StringComparison.Ordinal) && !p.Contains(@"\bin\", StringComparison.Ordinal)).ToList();
        var withApi = sources.Where(p => File.ReadAllText(p).Contains("MoveFileExW", StringComparison.Ordinal)).ToList();

        var file = Assert.Single(withApi);
        Assert.EndsWith(Path.Combine("Interop", "PendingFileRenameNative.cs"), file, StringComparison.Ordinal);
        var text = File.ReadAllText(file);
        Assert.Equal(1, text.Split("LibraryImport(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("REPLACE_EXISTING", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("COPY_ALLOWED", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MoveFileEx(source, slot, DelayUntilReboot)", text, StringComparison.Ordinal);
        Assert.Contains("private const uint DelayUntilReboot = 0x4;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTarget_ChecksEveryOtherFile_AndTheListedFileForTheRestOfTheList()
    {
        var project = File.ReadAllText(Path.Combine(PlatformDirectory, "Uninstaller.Platform.csproj"));

        Assert.Contains("AllowedNativeApiExceptions.txt", project, StringComparison.Ordinal);
        Assert.Contains("Include=\"@(Compile)\" Exclude=\"@(_AllowedFile)\"", project, StringComparison.Ordinal); // everyone else: the full list
        Assert.Contains("_BannedNativeApiHit Include=\"@(_AllowedFile)\"", project, StringComparison.Ordinal); // the listed file: without its own API only
        Assert.Contains("'@(_BannedNativeApiHit)' != ''", project, StringComparison.Ordinal);
    }

    [Fact]
    public void Schedule_PassesOnlyDelayUntilReboot_ExtendedPaths_AndNeverRetries()
    {
        var calls = new List<(string Source, string Slot)>();
        var renames = new WindowsPendingFileRenames((s, d) => { calls.Add((s, d)); return 0; }, TimeProvider.System);

        renames.Schedule(@"C:\app\busy.dll", @"C:\$UninstallerQuarantine\op\files\1");

        var call = Assert.Single(calls);
        Assert.Equal((@"\\?\C:\app\busy.dll", @"\\?\C:\$UninstallerQuarantine\op\files\1"), call);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Schedule_EmptySlot_IsRefused_NoDeleteForm_NativeNotCalled(string? slot)
    {
        var called = false;
        var renames = new WindowsPendingFileRenames((_, _) => { called = true; return 0; }, TimeProvider.System);

        Assert.ThrowsAny<ArgumentException>(() => renames.Schedule(@"C:\app\busy.dll", slot!));

        Assert.False(called);
        Assert.Throws<ArgumentException>(() => PendingFileRenameNative.Request(@"C:\a", string.Empty));
    }

    [Fact]
    public void Schedule_Win32Failure_BecomesSystemIoException()
    {
        var renames = new WindowsPendingFileRenames((_, _) => 5, TimeProvider.System);

        Assert.Equal(IoErrorKind.AccessDenied, Assert.Throws<SystemIoException>(() => renames.Schedule(@"C:\a\b", @"C:\q\1")).Kind);
    }

    /// <summary>R1-2: no public path to another flag; the import is reachable only through WindowsPendingFileRenames.</summary>
    [Fact]
    public void NativeRequest_HasNoFlagsParameter_AndNoPublicFlag()
    {
        var request = typeof(PendingFileRenameNative).GetMethod("Request", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal([typeof(string), typeof(string)], request.GetParameters().Select(p => p.ParameterType));
        Assert.DoesNotContain(typeof(PendingFileRenameNative).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic), f => f.IsPublic || f.IsAssembly);

    }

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
