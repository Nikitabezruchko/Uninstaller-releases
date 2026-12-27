using Microsoft.Extensions.Logging;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Diagnostics;

/// <summary>F-086 FR-1, FR-8, AC-6: the "logs" folder of the data directory.</summary>
public sealed class DiagnosticLogDirectoryTests
{
    private const string Logs = StorageWorld.Root + @"\logs";

    private static DiagnosticLogDirectory Create(StorageWorld world, ListLogger log) =>
        new(() => world.DataDirectory, world.Fs, world.Clock, () => log);

    [Fact]
    public void Prepare_CreatesLogsFolder_AndCleansOldFiles()
    {
        var world = new StorageWorld(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero)).WithPreparedRoot();
        world.Fs.AddFile($@"{Logs}\app-20200101.log", "old");

        var path = Create(world, new ListLogger<DiagnosticLogDirectory>()).Prepare();

        Assert.Equal(Logs, path);
        Assert.False(world.Fs.Exists($@"{Logs}\app-20200101.log"));
    }

    [Fact]
    public void Prepare_NewRoot_CreatesLogsAfterTheProtectedRoot()
    {
        var world = new StorageWorld();

        var path = Create(world, new ListLogger<DiagnosticLogDirectory>()).Prepare();

        Assert.Equal(Logs, path);
        Assert.True(world.Fs.GetEntry(Logs)!.IsDirectory);
    }

    [Fact]
    public void Prepare_LogsIsJunctionToSystemFolder_TouchesNothingAndDisablesLog_AC6()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(@"C:\Windows\Logs\app-20200101.log", "system file").AddJunction(Logs, @"C:\Windows\Logs");
        var log = new ListLogger<DiagnosticLogDirectory>();
        var directory = Create(world, log);

        Assert.Null(directory.Prepare());

        Assert.True(directory.IsFolderUnsafe);
        Assert.DoesNotContain(world.Mutations.All, m => m.Target.StartsWith(Logs, StringComparison.OrdinalIgnoreCase)
            || m.Target.StartsWith(@"C:\Windows\Logs", StringComparison.OrdinalIgnoreCase));
        Assert.True(world.Fs.Exists(@"C:\Windows\Logs\app-20200101.log"));
        Assert.Single(log.Warnings);
    }

    [Fact]
    public void Provider_WithJunctionLogs_ReportsUnsafeStatus_AndNeverWrites_AC6()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddDirectory(@"C:\Windows\Logs").AddJunction(Logs, @"C:\Windows\Logs");
        using var provider = new FileLoggerProvider(world.Fs, Create(world, new ListLogger<DiagnosticLogDirectory>()), world.Clock, LogWorld.Info);

        provider.CreateLogger("C").LogInformation("must not be written");

        Assert.True(provider.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal(DiagnosticLogStatus.DisabledLogsFolderUnsafe, provider.Status);
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind is Testing.Fakes.MutationKind.AppendLine);
    }

    [Fact]
    public void Prepare_UnusableDataDirectory_ReturnsNull_AndUnsafeFlagStaysFalse()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(StorageWorld.Root, "a file where the directory should be");
        var directory = Create(world, new ListLogger<DiagnosticLogDirectory>());

        Assert.Null(directory.Prepare());
        Assert.False(directory.IsFolderUnsafe);
    }
}
