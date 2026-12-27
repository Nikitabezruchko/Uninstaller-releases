using Microsoft.Extensions.Logging;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Diagnostics;

/// <summary>F-086 AC-1..AC-4, AC-7, AC-8: the file provider on a fake file system (S-17).</summary>
public sealed class FileLoggerProviderTests
{
    [Fact]
    public void Information_GoesToFileOfLocalDate_StartRecordFirst_AC1()
    {
        var world = new LogWorld();

        world.Provider.CreateLogger("Some.Category").LogInformation("hello");
        world.Flush();

        var lines = world.Lines("20261207");
        Assert.Equal(2, lines.Length);
        Assert.Contains("1.2.3", lines[0], StringComparison.Ordinal);
        Assert.Contains("Windows 11 (build 26100)", lines[0], StringComparison.Ordinal);
        Assert.Contains("64-bit", lines[0], StringComparison.Ordinal);
        Assert.Contains("elevated=True", lines[0], StringComparison.Ordinal);
        Assert.Equal("2026-12-07 10:15:30.000 +02:00 [Information] Some.Category hello", lines[1]);
        Assert.Equal(DiagnosticLogStatus.Active, world.Provider.Status);
    }

    [Fact]
    public void Debug_IsNotWritten_AC2()
    {
        var world = new LogWorld();
        var log = world.Provider.CreateLogger("C");

        log.LogDebug("secret debug text");
        log.LogTrace("secret trace text");
        log.LogInformation("visible");
        world.Flush();

        var text = string.Join('\n', world.Lines("20261207"));
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.Contains("visible", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Exception_WithInner_WritesTypesMessagesAndStacks_AC3()
    {
        var world = new LogWorld();
        Exception caught;
        try
        {
            ThrowOuter();
            throw new InvalidOperationException("unreachable");
        }
        catch (Exception e)
        {
            caught = e;
        }

        world.Provider.CreateLogger("C").LogError(caught, "failed {Thing}", "x");
        world.Flush();

        var text = string.Join('\n', world.Lines("20261207"));
        Assert.Contains("[Error]", text, StringComparison.Ordinal);
        Assert.Contains("failed x", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: outer message", text, StringComparison.Ordinal);
        Assert.Contains("System.ArgumentException: inner message", text, StringComparison.Ordinal);
        Assert.Contains(nameof(ThrowInner), text, StringComparison.Ordinal); // a stack frame of the inner exception
        Assert.Contains(nameof(ThrowOuter), text, StringComparison.Ordinal);
    }

    [Fact]
    public void MessageWithLineBreaks_StaysOneLine()
    {
        var world = new LogWorld();

        world.Provider.CreateLogger("C").LogInformation("first\r\nsecond\nthird");
        world.Flush();

        Assert.Equal(2, world.Lines("20261207").Length); // the start record and one line
        Assert.EndsWith("first second third", world.Lines("20261207")[1], StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsAroundMidnight_GoToTwoFiles_AC4()
    {
        var world = new LogWorld();
        world.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 7, 21, 59, 59, 900, TimeSpan.Zero)); // 23:59:59.900 local
        var log = world.Provider.CreateLogger("C");

        log.LogInformation("before midnight");
        world.Clock.Advance(TimeSpan.FromMilliseconds(200)); // 00:00:00.100 of the next day
        log.LogInformation("after midnight");
        world.Flush();

        Assert.Contains("before midnight", string.Join('\n', world.Lines("20261207")), StringComparison.Ordinal);
        Assert.DoesNotContain("after midnight", string.Join('\n', world.Lines("20261207")), StringComparison.Ordinal);
        Assert.Contains("after midnight", string.Join('\n', world.Lines("20261208")), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteFailure_Hundred_Records_NoException_LogDisabled_AC7()
    {
        var world = new LogWorld();
        world.Files.InjectFault(FakeFileSystemOperation.AppendLine, LogWorld.FileOf("20261207"), IoErrorKind.Other, times: 1000);
        var log = world.Provider.CreateLogger("C");

        for (var i = 0; i < 100; i++)
        {
            log.LogInformation("record {Index}", i);
        }

        world.Flush(); // the queue is drained, nothing was thrown into the caller
        Assert.Equal(DiagnosticLogStatus.DisabledWriteFailed, world.Provider.Status);
    }

    [Fact]
    public void UnusableDirectory_DisablesLogSilently_AC7()
    {
        var files = new FakeFileSystem();
        using var provider = new FileLoggerProvider(files, new FixedLogDirectory(null), TestClock.Create(), LogWorld.Info);

        provider.CreateLogger("C").LogInformation("dropped");

        Assert.True(provider.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal(DiagnosticLogStatus.DisabledDirectoryUnusable, provider.Status);
        Assert.True(files.Log.IsEmpty);
    }

    [Fact]
    public void DayFileOf50Megabytes_GetsOnlyOneLimitLine_AC8()
    {
        var files = Substitute.For<IFileSystem>();
        var path = LogWorld.FileOf("20261207");
        files.GetEntry(path).Returns(new FileSystemEntry(
            path, "app-20261207.log", false, FileAttributes.Normal, 50L * 1024 * 1024, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null));
        var written = new List<string>();
        files.When(f => f.AppendLine(Arg.Any<string>(), Arg.Any<string>())).Do(call => written.Add(call.ArgAt<string>(1)));
        var clock = TestClock.Create(new DateTimeOffset(2026, 12, 7, 8, 15, 30, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test+2", "test+2"));
        using var provider = new FileLoggerProvider(files, new FixedLogDirectory(LogWorld.Logs), clock, LogWorld.Info);
        var log = provider.CreateLogger("C");

        for (var i = 0; i < 10; i++)
        {
            log.LogInformation("record {Index}", i);
        }

        Assert.True(provider.Flush(TimeSpan.FromSeconds(10)));
        var line = Assert.Single(written);
        Assert.Contains("limit reached", line, StringComparison.Ordinal);
    }

    [Fact]
    public void QueueOverflow_DropsRecords_AndFlushStillCompletes()
    {
        using var gate = new ManualResetEventSlim();
        var files = Substitute.For<IFileSystem>();
        files.When(f => f.AppendLine(Arg.Any<string>(), Arg.Any<string>())).Do(_ => gate.Wait(TimeSpan.FromSeconds(30)));
        using var provider = new FileLoggerProvider(files, new FixedLogDirectory(LogWorld.Logs), TestClock.Create(), LogWorld.Info);
        var log = provider.CreateLogger("C");

        for (var i = 0; i < 10_100; i++)
        {
            log.LogInformation("record {Index}", i); // the writer is blocked: the queue overflows, the caller is never blocked
        }

        gate.Set();
        Assert.True(provider.Flush(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void Log_FromManyThreads_NeverBlocksAndAllRecordsArrive()
    {
        var world = new LogWorld();
        var log = world.Provider.CreateLogger("C");

        Parallel.For(0, 200, i => log.LogInformation("record {Index}", i));
        world.Flush();

        Assert.Equal(201, world.Lines("20261207").Length); // start record + 200
    }

    private static void ThrowOuter()
    {
        try
        {
            ThrowInner();
        }
        catch (ArgumentException inner)
        {
            throw new InvalidOperationException("outer message", inner);
        }
    }

    private static void ThrowInner() => throw new ArgumentException("inner message");
}
