using Uninstaller.Core.Shell;

namespace Uninstaller.Core.Tests.Shell;

/// <summary>F-078 AC-3: what is accepted as a path of "--uninstall".</summary>
public sealed class OpenRequestTests
{
    [Theory]
    [InlineData(@"C:\Apps\Foo\foo.exe")]
    [InlineData(@"D:\100% legit\Foo.LNK")]
    public void LocalExeAndLnk_AreAccepted(string path) => Assert.True(OpenRequest.IsValidSyntax(path));

    [Theory]
    [InlineData(@"C:\a.txt")]
    [InlineData(@"C:\Dir")]
    [InlineData("C:\\a\0.exe")]
    [InlineData("%VAR%")]
    [InlineData(@"C:\Dir\%TEMP%\a.exe")]
    [InlineData(@"\\server\share\a.exe")]
    [InlineData(@"\\?\C:\a.exe")]
    [InlineData(@"a.exe")]
    public void EverythingElse_IsRefused(string path) => Assert.False(OpenRequest.IsValidSyntax(path));

    [Fact]
    public void TooLong_IsRefused() => Assert.False(OpenRequest.IsValidSyntax(@"C:\" + new string('a', 40_000) + ".exe"));
}
