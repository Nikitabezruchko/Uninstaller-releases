using System.Text;
using Uninstaller.Core.Updates;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.Core.Tests.Updates;

/// <summary>F-081 FR-5 and the safety rules of the updates folder (S-03, S-13).</summary>
public sealed class UpdateDownloaderTests : IDisposable
{
    private const string Package = UpdateWorld.Folder + @"\Uninstaller-setup-2.0.0.exe";

    private readonly UpdateWorld _world = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task Verified_PackageStays_OnlyOwnOldPackagesAreDeleted()
    {
        _world.Publish();
        Assert.True(_world.Folders.Prepare());
        _world.Fs.AddFile(UpdateWorld.Folder + @"\Uninstaller-setup-1.5.0.exe", "old");
        _world.Fs.AddFile(UpdateWorld.Folder + @"\notes.txt", "foreign");
        _world.Fs.AddFile(UpdateWorld.Folder + @"\sub\Uninstaller-setup-1.0.0.exe", "nested");
        _world.Fs.AddFile(@"C:\Other\victim.exe", "foreign");
        _world.Fs.AddSymbolicLink(UpdateWorld.Folder + @"\Uninstaller-setup-1.1.0.exe", @"C:\Other\victim.exe", isDirectory: false);

        var status = await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct);

        Assert.Equal(UpdateDownloadStatus.Ready, status);
        Assert.Equal(_world.Package, _world.Fs.ReadAllBytes(Package));
        Assert.False(_world.Fs.Exists(UpdateWorld.Folder + @"\Uninstaller-setup-1.5.0.exe"));
        Assert.True(_world.Fs.Exists(UpdateWorld.Folder + @"\notes.txt"));
        Assert.True(_world.Fs.Exists(UpdateWorld.Folder + @"\sub\Uninstaller-setup-1.0.0.exe"));
        Assert.True(_world.Fs.Exists(UpdateWorld.Folder + @"\Uninstaller-setup-1.1.0.exe"));
        Assert.True(_world.Fs.Exists(@"C:\Other\victim.exe"));
        Assert.Equal(0, _world.Files.OpenHandles);
    }

    [Theory]
    [InlineData("hash", UpdateDownloadStatus.Damaged)]
    [InlineData("shorter", UpdateDownloadStatus.Damaged)]
    [InlineData("longer", UpdateDownloadStatus.Damaged)]
    [InlineData("content-length", UpdateDownloadStatus.Damaged)]
    [InlineData("http-redirect", UpdateDownloadStatus.Damaged)]
    [InlineData("redirect-loop", UpdateDownloadStatus.Failed)]
    [InlineData("not-found", UpdateDownloadStatus.Failed)]
    [InlineData("disk", UpdateDownloadStatus.Failed)]
    public async Task AnythingButAFullMatch_LeavesNoFile_AC5_AC7(string fault, UpdateDownloadStatus expected)
    {
        var other = (byte[])_world.Package.Clone();
        other[0] ^= 1;
        switch (fault)
        {
            case "hash": _world.Transport.Ok(UpdateWorld.PackageUrl, other); break;
            case "shorter": _world.Transport.Ok(UpdateWorld.PackageUrl, _world.Package[..^1]); break;
            case "longer": _world.Transport.Ok(UpdateWorld.PackageUrl, [.. _world.Package, 0]); break;
            case "content-length": _world.Transport.Ok(UpdateWorld.PackageUrl, _world.Package, length: 5); break;
            case "http-redirect": _world.Transport.Redirect(UpdateWorld.PackageUrl, "http://cdn.example.test/setup.exe"); break;
            case "redirect-loop": _world.Transport.Redirect(UpdateWorld.PackageUrl, UpdateWorld.PackageUrl); break;
            case "disk": _world.Publish(); _world.Files.DiskFull = true; break;
        }

        var status = await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct);

        Assert.Equal(expected, status);
        Assert.False(_world.Fs.Exists(Package));
        Assert.Equal(0, _world.Files.OpenHandles);
        Assert.Empty(_world.Runner.Calls);
        Assert.Empty(_world.Journal.Entries);
    }

    [Fact]
    public async Task HttpsRedirect_IsFollowed()
    {
        _world.Transport.Redirect(UpdateWorld.PackageUrl, "/cdn/setup.exe", 307);
        _world.Transport.Ok("https://updates.example.test/cdn/setup.exe", _world.Package);

        Assert.Equal(UpdateDownloadStatus.Ready, await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct));
    }

    [Theory]
    [InlineData(5, UpdateDownloadStatus.Ready)]
    [InlineData(6, UpdateDownloadStatus.Failed)]
    public async Task AtMostFiveRedirects(int redirects, UpdateDownloadStatus expected)
    {
        var url = UpdateWorld.PackageUrl;
        for (var hop = 1; hop <= redirects; hop++)
        {
            var next = $"https://updates.example.test/hop{hop}";
            _world.Transport.Redirect(url, next);
            url = next;
        }

        _world.Transport.Ok(url, _world.Package);

        Assert.Equal(expected, await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stalled_CancelledByUserOrByTimeout_FileRemoved_AC7(bool byUser)
    {
        _world.Transport.Stall(UpdateWorld.PackageUrl);
        using var cancel = new CancellationTokenSource();
        var download = _world.Downloader().DownloadAsync(_world.Manifest(), null, cancel.Token);
        while (!_world.Fs.Exists(Package))
        {
            await Task.Delay(5, Ct);
        }

        await Task.Delay(50, Ct);
        if (byUser)
        {
            await cancel.CancelAsync();
        }
        else
        {
            _world.Time.Advance(TimeSpan.FromSeconds(10));
        }

        var status = await download.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(byUser ? UpdateDownloadStatus.Cancelled : UpdateDownloadStatus.Failed, status);
        Assert.False(_world.Fs.Exists(Package));
    }

    [Theory]
    [InlineData("writable")]
    [InlineData("owner")]
    [InlineData("link")]
    public async Task UntrustedFolder_NothingIsWrittenOrDeleted(string fault)
    {
        _world.Publish();
        Assert.True(_world.Data.TryPrepare());
        var foreign = UpdateWorld.Folder + @"\Uninstaller-setup-1.5.0.exe";
        if (fault == "link")
        {
            _world.Fs.AddFile(@"C:\Other\Uninstaller-setup-1.5.0.exe", Encoding.ASCII.GetBytes("foreign"));
            _world.Fs.AddJunction(UpdateWorld.Folder, @"C:\Other");
        }
        else
        {
            _world.Fs.AddFile(foreign, "foreign");
            if (fault == "writable")
            {
                _world.Fs.GrantUsersWrite(UpdateWorld.Folder);
            }
            else
            {
                _world.Fs.SetOwner(UpdateWorld.Folder, "S-1-5-21-1-2-3-1001");
            }
        }

        var status = await _world.Downloader().DownloadAsync(_world.Manifest(), null, Ct);
        _world.Folders.Clean();

        Assert.Equal(UpdateDownloadStatus.Failed, status);
        Assert.True(_world.Fs.Exists(foreign));
        Assert.Empty(_world.Transport.Requests);
    }
}
