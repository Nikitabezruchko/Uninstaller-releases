using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Updates;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.Core.Tests.Updates;

/// <summary>F-081 FR-6 on a fake process runner (S-17: nothing is started).</summary>
public sealed class UpdateInstallerTests : IDisposable
{
    private const string Package = UpdateWorld.Folder + @"\Uninstaller-setup-2.0.0.exe";

    private readonly UpdateWorld _world = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _world.Dispose();

    private async Task DownloadAsync()
    {
        _world.Publish();
        Assert.Equal(UpdateDownloadStatus.Ready, await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct));
    }

    [Fact]
    public async Task Verified_StartedOnceByFullPath_WhilePinned_Journaled_AC6()
    {
        await DownloadAsync();
        var deleteRefused = false;
        _world.Runner.OnRun = (_, _) =>
        {
            deleteRefused = Record.Exception(() => _world.Fs.DeleteFile(Package)) is SystemIoException { Kind: IoErrorKind.Busy };
            return 0;
        };

        var status = await _world.Installer().InstallAsync(_world.Manifest(), Ct);

        Assert.Equal(UpdateInstallStatus.Started, status);
        Assert.Equal((Package, "/SILENT /NORESTART /RELAUNCH=1"), Assert.Single(_world.Runner.Calls));
        Assert.True(deleteRefused);
        var entry = Assert.Single(_world.Journal.Entries);
        Assert.Equal((JournalActionKind.UpdateInstallStarted, JournalResult.Ok), (entry.Kind, entry.Result));
        Assert.Equal(("1.0.0", "2.0.0", "signature+sha256"), (entry.Data["from"], entry.Data["to"], entry.Data["verification"]));
        Assert.Equal(0, _world.Files.OpenHandles);
    }

    [Fact]
    public async Task FileWork_IsNotDoneOnTheCallersThread()
    {
        await DownloadAsync();
        var threads = new System.Collections.Concurrent.ConcurrentQueue<int>();
        _world.Fs.OnOperation = (_, _) => threads.Enqueue(Environment.CurrentManagedThreadId);

        // A dedicated thread stands for the UI thread: the pool can never run the installer's work on it.
        var caller = 0;
        Task<UpdateInstallStatus>? install = null;
        var ui = new Thread(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            install = _world.Installer().InstallAsync(_world.Manifest(), Ct);
        });
        ui.Start();
        ui.Join();

        Assert.Equal(UpdateInstallStatus.Started, await install!);
        Assert.NotEmpty(threads);
        Assert.DoesNotContain(caller, threads);
    }

    [Fact]
    public async Task InstallerThatNeverExits_IsNotWaitedFor_AndKeepsRunning()
    {
        await DownloadAsync();
        _world.Runner.Hold = true;

        var status = await _world.Installer().InstallAsync(_world.Manifest(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(UpdateInstallStatus.Started, status);
        Assert.Equal(1, _world.Runner.Alive);
    }

    [Fact]
    public async Task StartFailed_JournaledAsError()
    {
        await DownloadAsync();
        _world.Runner.FailStart = true;

        Assert.Equal(UpdateInstallStatus.StartFailed, await _world.Installer().InstallAsync(_world.Manifest(), Ct));
        Assert.Equal(JournalResult.Error, Assert.Single(_world.Journal.Entries).Result);
    }

    [Fact]
    public async Task Blocked_NothingStarted_FileStays_AC6()
    {
        await DownloadAsync();
        _world.Gate.Blocked = true;

        Assert.Equal(UpdateInstallStatus.Blocked, await _world.Installer().InstallAsync(_world.Manifest(), Ct));
        Assert.Empty(_world.Runner.Calls);
        Assert.Empty(_world.Journal.Entries);
        Assert.True(_world.Fs.Exists(Package));
        Assert.Equal(0, _world.Files.OpenHandles);
    }

    [Fact]
    public async Task FileChangedAfterDownload_NotStarted_Deleted()
    {
        await DownloadAsync();
        var changed = (byte[])_world.Package.Clone();
        changed[0] ^= 1;
        _world.Fs.AddFile(Package, changed);

        Assert.Equal(UpdateInstallStatus.Damaged, await _world.Installer().InstallAsync(_world.Manifest(), Ct));
        Assert.Empty(_world.Runner.Calls);
        Assert.False(_world.Fs.Exists(Package));
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.0")]
    public async Task EqualOrOlderVersion_NotStarted(string version)
    {
        Assert.True(_world.Folders.Prepare());
        _world.Fs.AddFile(_world.Folders.FileFor(_world.Manifest(version).Version), _world.Package);

        Assert.Equal(UpdateInstallStatus.Failed, await _world.Installer().InstallAsync(_world.Manifest(version), Ct));
        Assert.Empty(_world.Runner.Calls);
    }

    [Theory]
    [InlineData("writable-folder", UpdateInstallStatus.Failed)]
    [InlineData("link", UpdateInstallStatus.Damaged)]
    [InlineData("foreign-file", UpdateInstallStatus.FolderNotClean)]
    [InlineData("foreign-folder", UpdateInstallStatus.FolderNotClean)]
    public async Task UntrustedFolderLinkOrNeighbour_NotStarted(string fault, UpdateInstallStatus expected)
    {
        await DownloadAsync();
        switch (fault)
        {
            case "writable-folder": _world.Fs.GrantUsersWrite(UpdateWorld.Folder); break;
            case "link":
                _world.Fs.AddFile(@"C:\Other\setup.exe", _world.Package);
                _world.Fs.DeleteFile(Package);
                _world.Fs.AddSymbolicLink(Package, @"C:\Other\setup.exe", isDirectory: false);
                break;
            case "foreign-file": _world.Fs.AddFile(UpdateWorld.Folder + @"\version.dll", "planted"); break;
            default: _world.Fs.AddDirectory(UpdateWorld.Folder + @"\Uninstaller-setup-2.0.0.exe.local"); break;
        }

        Assert.Equal(expected, await _world.Installer().InstallAsync(_world.Manifest(), Ct));
        Assert.Empty(_world.Runner.Calls);
        Assert.Empty(_world.Journal.Entries);
    }

    [Fact]
    public async Task BusyPackage_IsNotReportedAsDamaged_AndStays()
    {
        await DownloadAsync();
        _world.Fs.MarkBusy(Package, blockReads: true);

        Assert.Equal(UpdateInstallStatus.Failed, await _world.Installer().InstallAsync(_world.Manifest(), Ct));
        Assert.Empty(_world.Runner.Calls);
        Assert.True(_world.Fs.Exists(Package));
    }

    [Fact]
    public async Task LateStartupCleanup_KeepsTheFreshPackage()
    {
        await DownloadAsync();

        _world.Folders.Clean();

        Assert.True(_world.Fs.Exists(Package));
    }

    [Fact]
    public void Cleanup_DuringADownload_LeavesTheClaimedPackage()
    {
        Assert.True(_world.Folders.Prepare());
        _world.Folders.Claim(Package);
        _world.Fs.AddFile(Package, _world.Package);

        _world.Folders.Clean();

        Assert.True(_world.Fs.Exists(Package));
    }

    [Fact]
    public async Task CancelledBeforeTheStart_NothingStarted()
    {
        await DownloadAsync();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        Assert.Equal(UpdateInstallStatus.Failed, await _world.Installer().InstallAsync(_world.Manifest(), cancel.Token));
        Assert.Empty(_world.Runner.Calls);
    }
}
