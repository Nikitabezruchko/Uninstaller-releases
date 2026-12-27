namespace Uninstaller.Platform.IntegrationTests;

public sealed class ProcessArchitectureTests
{
    [Fact]
    public void TestProcess_Is64Bit()
    {
        // Platform code relies on a native 64-bit process: no WOW64 file system redirection (ADR-001 p.5). No I/O.
        Assert.True(System.Environment.Is64BitProcess);
    }
}
