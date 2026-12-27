using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests.Units;

/// <summary>F-003 FR-20: literal path validation before any OS call (pure, no I/O).</summary>
public sealed class LiteralPathTests
{
    [Theory]
    [InlineData(@"c:\a\b", @"C:\", @"C:\a\b")]
    [InlineData(@"C:\", @"C:\", @"C:\")]
    [InlineData(@"C:\a\", @"C:\", @"C:\a")]
    [InlineData(@"\\server\share\x", @"\\server\share\", @"\\server\share\x")]
    [InlineData(@"\\server\share", @"\\server\share\", @"\\server\share\")]
    public void Parse_ValidForms_RootUpperCasedAndDisplayLiteral(string path, string root, string display)
    {
        var parsed = LiteralPath.Parse(path);

        Assert.Equal(root, parsed.Root);
        Assert.Equal(display, parsed.Display);
    }

    [Fact]
    public void Win32Extended_LocalAndUnc()
    {
        Assert.Equal(@"\\?\C:\a\b", LiteralPath.Parse(@"C:\a\b").Win32Extended);
        Assert.Equal(@"\\?\UNC\srv\sh\a", LiteralPath.Parse(@"\\srv\sh\a").Win32Extended);
        Assert.Equal(@"\\srv\sh\a", LiteralPath.FromExtended(@"\\?\UNC\srv\sh\a"));
        Assert.Equal(@"C:\a", LiteralPath.FromExtended(@"\\?\C:\a"));
    }

    [Theory]
    [InlineData(@"a\b")]
    [InlineData(@"C:a")]
    [InlineData(@"C:/a")]
    [InlineData(@"\\?\C:\a")]
    [InlineData(@"\\.\C:\a")]
    [InlineData(@"C:\a\\b")]
    [InlineData(@"C:\a\.\b")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"\\server")]
    public void Parse_NotLiteralAbsolute_ArgumentException(string path) =>
        Assert.Throws<ArgumentException>(() => LiteralPath.Parse(path));

    [Theory]
    [InlineData(@"C:\a.\b")]
    [InlineData(@"C:\a\b ")]
    [InlineData(@"C:\a\b.")]
    [InlineData(@"C:\a\b?c")]
    [InlineData(@"C:\a\b:stream")]
    [InlineData("C:\\a\\b\u0001")]
    public void Parse_TwinNamesAndInvalidChars_InvalidPath(string path)
    {
        var e = Assert.Throws<SystemIoException>(() => LiteralPath.Parse(path));
        Assert.Equal(IoErrorKind.InvalidPath, e.Kind);
    }

    [Fact]
    public void Parse_Lengths_SegmentOver255AndPathOverMax_InvalidPath()
    {
        Assert.Equal(255, LiteralPath.Parse(@"C:\" + new string('a', 255)).Name.Length);

        var segment = Assert.Throws<SystemIoException>(() => LiteralPath.Parse(@"C:\" + new string('a', 256)));
        Assert.Equal(IoErrorKind.InvalidPath, segment.Kind);

        var longPath = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('a', 200), 170));
        var tooLong = Assert.Throws<SystemIoException>(() => LiteralPath.Parse(longPath));
        Assert.Equal(IoErrorKind.InvalidPath, tooLong.Kind);
    }

    [Fact]
    public void Parse_Null_ArgumentNullException() => Assert.Throws<ArgumentNullException>(() => LiteralPath.Parse(null!));

    [Fact]
    public void IsSameOrInside_SegmentBoundary_IgnoreCase()
    {
        var parent = LiteralPath.Parse(@"C:\App");

        Assert.True(LiteralPath.Parse(@"c:\app\x").IsSameOrInside(parent));
        Assert.True(LiteralPath.Parse(@"C:\APP").IsSameOrInside(parent));
        Assert.False(LiteralPath.Parse(@"C:\AppData").IsSameOrInside(parent));
        Assert.False(LiteralPath.Parse(@"D:\App\x").IsSameOrInside(parent));
    }
}
