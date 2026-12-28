using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Reports;

namespace Uninstaller.Platform.IntegrationTests.Reports;

/// <summary>F-094 FR-5, in the sandbox only (S-17).</summary>
public sealed class WindowsReportFilesTests : SandboxTestBase
{
    [Fact]
    public void SaveNew_NeverReplaces_AndReadKeepsTheLimit()
    {
        var files = new WindowsReportFiles();

        var first = files.SaveNew(Sandbox.Directory, "report", new byte[] { 1, 2, 3 });
        var second = files.SaveNew(Sandbox.Directory, "report", new byte[] { 4 });

        Assert.Equal(Path.Combine(Sandbox.Directory, "report.zip"), first);
        Assert.Equal(Path.Combine(Sandbox.Directory, "report-2.zip"), second);
        Assert.Equal([1, 2, 3], files.Read(first, 3));
        Assert.Null(files.Read(first, 2));
        Assert.Null(files.Read(Path.Combine(Sandbox.Directory, "missing.png"), 100));
    }
}
