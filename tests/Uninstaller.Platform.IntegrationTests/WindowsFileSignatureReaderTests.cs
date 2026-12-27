using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests;

public sealed class WindowsFileSignatureReaderTests
{
    [Fact]
    public void SignedFile_SignerIsNamed_UnsignedFile_Null()
    {
        var reader = new WindowsFileSignatureReader();
        var dotnet = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");

        Assert.NotNull(reader.SignerOf(dotnet)); // signed as ".NET" or "Microsoft Corporation"
        Assert.Null(reader.SignerOf(typeof(WindowsFileSignatureReaderTests).Assembly.Location));
    }
}
