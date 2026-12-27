using Uninstaller.Core.Paths;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Paths;

/// <summary>F-007: accepted inputs and their canonical form.</summary>
public sealed class PathNormalizerTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault();

    private PathNormalizer Normalizer => new(_system.Environment, _system.FileSystem);

    private NormalizedPath Accept(string input, PathInputKind kind = PathInputKind.Text)
    {
        var result = Normalizer.Normalize(input, kind);
        Assert.True(result.IsSuccess, $"'{input}' was rejected: {result.Reason}");
        Assert.Equal(PathRejectReason.None, result.Reason);
        return result.Value;
    }

    /// <summary>AC-4.</summary>
    [Fact]
    public void Variable_IsExpanded_AndTrailingSeparatorRemoved()
    {
        var path = Accept(@"%ProgramFiles(x86)%\Steam\");

        Assert.Equal(Accept(@"C:\Program Files (x86)\Steam"), path);
        Assert.Equal(@"C:\Program Files (x86)\Steam", path.Value);
    }

    /// <summary>AC-6, FR-13: 8.3 expanded through the FS, case of the FS kept.</summary>
    [Fact]
    public void ShortName_IsExpanded()
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files (x86)\Steam");
        _system.FileSystem.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");

        var path = Accept(@"C:\PROGRA~2\Steam\");

        Assert.Equal(Accept(@"c:\program files (x86)\steam"), path);
        Assert.Equal(@"C:\Program Files (x86)\Steam", path.Value);
    }

    /// <summary>FR-11: the existing prefix is expanded; the missing tail without 8.3 shapes is kept.</summary>
    [Fact]
    public void ShortName_ExistingPrefixExpanded_MissingTailKept()
    {
        _system.FileSystem.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");

        var path = Accept(@"C:\PROGRA~2\NewApp\Foo~Bar");

        Assert.Equal(@"C:\Program Files (x86)\NewApp\Foo~Bar", path.Value);
    }

    /// <summary>AC-8: a long name with '~' is not an 8.3 alias.</summary>
    [Fact]
    public void TildeInLongName_IsKept()
    {
        _system.FileSystem.AddDirectory(@"C:\Data\Foo~Bar");

        Assert.Equal(@"C:\Data\Foo~Bar\x", Accept(@"C:\Data\Foo~Bar\x").Value);
    }

    /// <summary>AC-9, NFR-1: no '~' — no file-system call at all.</summary>
    [Fact]
    public void WithoutTilde_FileSystemIsNotCalled()
    {
        Accept(@"C:\Users\u\AppData\Roaming\App");

        foreach (var operation in Enum.GetValues<FakeFileSystemOperation>())
        {
            Assert.Equal(0, _system.FileSystem.CallCount(operation));
        }
    }

    /// <summary>AC-10: one pair of enclosing quotes is removed from text input.</summary>
    [Fact]
    public void Text_QuotedPath_IsUnquoted()
    {
        Assert.Equal(@"C:\App\x.exe", Accept("\"C:\\App\\x.exe\"").Value);
    }

    /// <summary>Edge case: whitespace inside the quotes is trimmed again.</summary>
    [Fact]
    public void Text_WhitespaceInsideQuotes_IsTrimmed()
    {
        Assert.Equal(@"C:\App", Accept("\" C:\\App \"").Value);
    }

    /// <summary>AC-11, FR-7, FR-8.</summary>
    [Fact]
    public void SeparatorsDotsAndDriveLetter_AreCanonical()
    {
        var path = Accept("c:/program files//App/./sub/../x");

        Assert.Equal(@"C:\program files\App\x", path.Value);
        Assert.Equal(Accept(@"C:\Program Files\App\x"), path);
    }

    /// <summary>AC-12 and the edge case of 200 "..": never above the volume root.</summary>
    [Fact]
    public void DotDot_StopsAtVolumeRoot()
    {
        Assert.Equal(Accept(@"C:\Windows"), Accept(@"C:\..\..\Windows"));
        Assert.Equal(@"C:\", Accept(@"C:\App\" + string.Join('\\', Enumerable.Repeat("..", 200))).Value);
    }

    /// <summary>AC-15, FR-6.</summary>
    [Fact]
    public void ExtendedPrefixes_AreRemoved()
    {
        Assert.Equal(@"C:\App\x", Accept(@"\\?\C:\App\x", PathInputKind.Literal).Value);
        Assert.Equal(@"\\srv\share\x", Accept(@"\\?\UNC\srv\share\x", PathInputKind.Literal).Value);
    }

    /// <summary>AC-18, FR-12: long paths are kept whole.</summary>
    [Fact]
    public void LongPath_IsNotTruncated()
    {
        var input = @"C:\" + string.Join('\\', Enumerable.Repeat("segment", 40));
        Assert.True(input.Length > 300);

        Assert.Equal(input, Accept(input, PathInputKind.Literal).Value);
    }

    /// <summary>AC-29: text input has its outer whitespace trimmed (FR-3).</summary>
    [Fact]
    public void Text_TrailingSpace_IsTrimmed()
    {
        Assert.Equal(@"C:\ProgramData\Vendor", Accept(@"C:\ProgramData\Vendor ").Value);
    }

    /// <summary>A lone '%' is an ordinary character (design §3.1 step 3); the environment is consulted only when '%' is present.</summary>
    [Fact]
    public void LonePercent_IsAccepted()
    {
        Assert.Equal(@"C:\50%\x", Accept(@"C:\50%\x").Value);
    }
}
