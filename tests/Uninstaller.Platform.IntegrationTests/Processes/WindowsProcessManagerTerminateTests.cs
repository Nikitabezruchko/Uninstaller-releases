using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Processes;

namespace Uninstaller.Platform.IntegrationTests.Processes;

/// <summary>BUG-047-02: ends only the helper this test starts in its own sandbox (S-17).</summary>
public sealed class WindowsProcessManagerTerminateTests : SandboxTestBase
{
    [Fact]
    public async Task TerminatesOnlyTheVerifiedInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "ProcessHelper")))
        {
            File.Copy(file, Path.Combine(Sandbox.Directory, Path.GetFileName(file)));
        }

        File.WriteAllText(Path.Combine(Sandbox.Directory, "sandbox.marker"), "");
        using var helper = Process.Start(new ProcessStartInfo(Path.Combine(Sandbox.Directory, "Uninstaller.ProcessHelper.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "child", "60" },
            WorkingDirectory = Sandbox.Directory,
        })!;
        try
        {
            var instance = WindowsProcessManager.Read(helper);
            var manager = new WindowsProcessManager();
            var timeout = TimeSpan.FromSeconds(5);

            var other = instance with { StartTimeUtcTicks = instance.StartTimeUtcTicks - 1 };
            Assert.Equal(CloseResult.Changed, await manager.TerminateAsync(other, timeout, ct));
            Assert.Equal(CloseResult.Changed, await manager.TerminateAsync(instance with { Path = instance.Path + ".x" }, timeout, ct));
            Assert.False(helper.HasExited);

            Assert.Equal(CloseResult.Closed, await manager.TerminateAsync(instance, timeout, ct));
            Assert.True(helper.HasExited);
        }
        finally
        {
            // The helper ends by itself once "stop" exists.
            File.WriteAllText(Path.Combine(Sandbox.Directory, "stop"), "");
            await helper.WaitForExitAsync(CancellationToken.None);
            await ReleaseAsync();
        }
    }

    /// <summary>Windows may hold the image of a terminated process (or a scan of the fresh copy) a moment longer than the process.</summary>
    private async Task ReleaseAsync()
    {
        var waited = Stopwatch.StartNew();
        foreach (var file in Directory.GetFiles(Sandbox.Directory, "Uninstaller.ProcessHelper.*"))
        {
            while (File.Exists(file) && waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100, CancellationToken.None);
                }
            }
        }
    }
}
