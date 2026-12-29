using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Processes;

namespace Uninstaller.Platform.IntegrationTests.Processes;

public sealed class WindowsProcessRunnerTests : SandboxTestBase, IProgress<UninstallerProgress>
{
    private readonly ConcurrentQueue<UninstallerProgress> _progress = new();
    private readonly WindowsProcessRunner _runner = new(TimeProvider.System);
    private readonly string _exe;

    public WindowsProcessRunnerTests()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "ProcessHelper")))
        {
            File.Copy(file, Path.Combine(Sandbox.Directory, Path.GetFileName(file)));
        }

        File.WriteAllText(Path.Combine(Sandbox.Directory, "sandbox.marker"), "");
        _exe = Path.Combine(Sandbox.Directory, "Uninstaller.ProcessHelper.exe");
    }

    void IProgress<UninstallerProgress>.Report(UninstallerProgress value) => _progress.Enqueue(value);

    private sealed class FailingObserver : IProgress<UninstallerProgress>
    {
        public int Calls { get; private set; }

        public void Report(UninstallerProgress value)
        {
            Calls++;
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task BrokenObserverDoesNotInterruptWaiting()
    {
        var observer = new FailingObserver();
        var result = await _runner.RunAsync(_exe, "exit \"two words\"", observer, TestContext.Current.CancellationToken);
        Assert.Equal(1, observer.Calls);
        Assert.Equal(new ProcessRunResult(ProcessRunState.Completed, 42), result);
    }

    [Fact]
    public async Task ReturnsRootCodeWithQuotedArgumentAndCorrectWorkingDirectory()
    {
        var result = await _runner.RunAsync(_exe, "exit \"two words\"", null, TestContext.Current.CancellationToken);
        Assert.Equal(new ProcessRunResult(ProcessRunState.Completed, 42), result);
    }

    [Theory]
    [InlineData("window", true)]
    [InlineData("windowless", false)]
    public async Task ReportsWhetherTheProcessShowsAWindow(string mode, bool expected)
    {
        var result = await _runner.RunAsync(_exe, mode, this, TestContext.Current.CancellationToken);
        Assert.Equal(new ProcessRunResult(ProcessRunState.Completed, 0), result);
        // The very last report may see the process closing its window; the first ones may see the console.
        Assert.Equal(expected, _progress.Where(p => p.Elapsed > TimeSpan.FromSeconds(1)).Any(p => p.HasWindow == true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForCopyUnlessCancelled(bool cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var watch = Stopwatch.StartNew();
        var run = _runner.RunAsync(_exe, cancel ? "spawn 60" : "spawn 5", this, stopWaiting.Token);
        var ready = Path.Combine(Sandbox.Directory, "ready");
        Process? copy = null;
        try
        {
            while (!File.Exists(ready))
            {
                if (run.IsCompleted)
                {
                    Assert.Fail($"Unexpected early completion: {await run}");
                }

                await Task.Delay(20, timeout.Token);
            }

            copy = Process.GetProcessById(int.Parse(File.ReadAllText(ready), CultureInfo.InvariantCulture));
            _ = copy.SafeHandle; // Retain the kernel object so ExitTime remains available after the copy exits.
            if (cancel)
            {
                var response = Stopwatch.StartNew();
                stopWaiting.Cancel();
                Assert.Equal(new ProcessRunResult(ProcessRunState.WaitStopped), await run);
                Assert.True(response.Elapsed <= TimeSpan.FromMilliseconds(500));
                await Task.Delay(2000, timeout.Token);
                Assert.False(copy.HasExited);
            }
            else
            {
                var result = await run;
                var returned = DateTime.UtcNow;
                // F-057 FR-5: the helper ends before its copy, and the result says so.
                Assert.Equal(new ProcessRunResult(ProcessRunState.Completed, 0, ChildrenOutlivedRoot: true), result);
                Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(5));
                Assert.True(copy.HasExited);
                Assert.InRange(returned - copy.ExitTime.ToUniversalTime(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
                Assert.True(_progress.Count >= 5);
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(Sandbox.Directory, "stop"), "");
            if (copy is not null)
            {
                using (copy)
                {
                    await copy.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
            }

            await run;
        }
    }
}
