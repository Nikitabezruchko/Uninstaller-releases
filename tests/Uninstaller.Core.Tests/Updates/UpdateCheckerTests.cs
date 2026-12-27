using System.Security.Cryptography;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Updates;
using Uninstaller.Testing.Fakes;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.Core.Tests.Updates;

/// <summary>F-081 FR-1…FR-3, FR-7 on a fake network and clock (S-17).</summary>
public sealed class UpdateCheckerTests : IDisposable
{
    private readonly UpdateWorld _world = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _world.Dispose();

    [Theory]
    [InlineData(25, true, 1)]
    [InlineData(2, true, 0)]
    [InlineData(25, false, 0)]
    [InlineData(-5, true, 1)] // the stored date is in the future
    [InlineData(null, true, 1)] // never checked
    public async Task Automatic_RequestsOnlyWhenDueAndEnabled_ManualAlways_AC1(int? hoursAgo, bool enabled, int expected)
    {
        _world.Publish();
        var last = hoursAgo is { } h ? _world.Time.GetUtcNow().AddHours(-h) : (DateTimeOffset?)null;
        await _world.Settings.SaveAsync(_world.Settings.Current with { LastUpdateCheckUtc = last, CheckUpdatesAutomatically = enabled }, Ct);

        await _world.Checker().CheckAsync(manual: false, Ct);
        Assert.Equal(expected, _world.Transport.Requests.Count);

        var manual = await _world.Checker().CheckAsync(manual: true, Ct);
        Assert.Equal(expected + 1, _world.Transport.Requests.Count);
        Assert.Equal(UpdateCheckStatus.Available, manual.Status);
        Assert.Equal("Uninstaller/1.0.0", _world.Transport.Requests[^1].UserAgent);
    }

    [Theory]
    [InlineData(null, "key")]
    [InlineData("http://updates.example.test/m.json", "key")]
    [InlineData("https://user@updates.example.test/m.json", "key")]
    [InlineData(UpdateWorld.ManifestUrl, null)]
    [InlineData(UpdateWorld.ManifestUrl, "bm90IGEga2V5")]
    public async Task InactiveConfiguration_NoRequest_NoWrite(string? url, string? key)
    {
        _world.Config = UpdateConfig.Create(url, key == "key" ? Convert.ToBase64String(_world.PublicKey) : key, "1.0.0+abc");

        var result = await _world.Checker().CheckAsync(manual: true, Ct);

        Assert.False(_world.Config.IsActive);
        Assert.Equal(UpdateCheckStatus.Inactive, result.Status);
        Assert.Empty(_world.Transport.Requests);
        Assert.Null(_world.Settings.Current.LastUpdateCheckUtc);
        Assert.False(_world.Fs.Exists(UpdateWorld.Folder));
    }

    [Fact]
    public void ActiveConfiguration_FromBuildValues()
    {
        var config = UpdateConfig.Create(UpdateWorld.ManifestUrl, Convert.ToBase64String(_world.PublicKey), "0.3.1-rc.1+abc");

        Assert.True(config.IsActive);
        Assert.Equal(new AppVersion(0, 3, 1), config.Current);
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData("other-body")]
    [InlineData("http")]
    [InlineData("too-big")]
    [InlineData("other-product")]
    [InlineData("junk")]
    [InlineData("huge-answer")]
    [InlineData("http-redirect")]
    public async Task UntrustedManifest_Rejected_NoPackageRequest_AC2(string fault)
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var body = _world.Body();
        switch (fault)
        {
            case "wrong-key": _world.Transport.Ok(UpdateWorld.ManifestUrl, _world.Envelope(body, signer: other)); break;
            case "other-body": _world.Transport.Ok(UpdateWorld.ManifestUrl, _world.Envelope(body, signedBody: _world.Body("3.0.0"))); break;
            case "http": _world.Transport.Ok(UpdateWorld.ManifestUrl, _world.Envelope(_world.Body(url: "http://updates.example.test/setup.exe"))); break;
            case "too-big": _world.Transport.Ok(UpdateWorld.ManifestUrl, _world.Envelope(_world.Body(size: 300L << 20))); break;
            case "other-product": _world.Transport.Ok(UpdateWorld.ManifestUrl, _world.Envelope(_world.Body(product: "Frost"))); break;
            case "junk": _world.Transport.Ok(UpdateWorld.ManifestUrl, Encoding.ASCII.GetBytes("{ not json")); break;
            case "huge-answer": _world.Transport.Ok(UpdateWorld.ManifestUrl, new byte[70 * 1024]); break;
            default: _world.Transport.Redirect(UpdateWorld.ManifestUrl, "http://updates.example.test/m.json"); break;
        }

        var result = await _world.Checker().CheckAsync(manual: false, Ct);

        Assert.Equal(UpdateCheckStatus.Rejected, result.Status);
        Assert.Null(result.Manifest);
        Assert.Single(_world.Transport.Requests);
    }

    [Theory]
    [InlineData("1.0.1", UpdateCheckStatus.Available)]
    [InlineData("1.0.0", UpdateCheckStatus.UpToDate)]
    [InlineData("0.9.9", UpdateCheckStatus.UpToDate)]
    public async Task OnlyAStrictlyNewerVersionIsOffered_AC3(string version, UpdateCheckStatus expected)
    {
        _world.Publish(version);

        Assert.Equal(expected, (await _world.Checker().CheckAsync(manual: true, Ct)).Status);
    }

    [Fact]
    public async Task SkippedVersionIsNotOffered_ANewerOneIs_AC3()
    {
        _world.Publish("2.0.0");
        await _world.Settings.UpdateAsync(s => s with { SkippedUpdateVersion = "2.0.0" }, Ct);

        Assert.Equal(UpdateCheckStatus.UpToDate, (await _world.Checker().CheckAsync(manual: true, Ct)).Status);

        _world.Publish("2.0.1");
        Assert.Equal(UpdateCheckStatus.Available, (await _world.Checker().CheckAsync(manual: true, Ct)).Status);
    }

    [Fact]
    public async Task NetworkFailures_AreAStatus_AndCountAsAnAttempt_AC7()
    {
        // 404 (no route)
        Assert.Equal(UpdateCheckStatus.Failed, (await _world.Checker().CheckAsync(manual: false, Ct)).Status);
        Assert.Equal(UpdateCheckStatus.NotDue, (await _world.Checker().CheckAsync(manual: false, Ct)).Status);

        _world.Transport.On(UpdateWorld.ManifestUrl, _ => throw new HttpRequestException("no network"));
        Assert.Equal(UpdateCheckStatus.Failed, (await _world.Checker().CheckAsync(manual: true, Ct)).Status);
    }

    [Fact]
    public async Task SilentServer_TimesOutAfterTenSeconds_AC7()
    {
        _world.Transport.Stall(UpdateWorld.ManifestUrl);
        var check = _world.Checker().CheckAsync(manual: true, Ct);
        await WaitForRequestAsync();

        _world.Time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(UpdateCheckStatus.Failed, (await check.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Status);
    }

    [Fact]
    public async Task Cancellation_ReturnsQuickly_AC7()
    {
        _world.Transport.Stall(UpdateWorld.ManifestUrl);
        using var cancel = new CancellationTokenSource();
        var check = _world.Checker().CheckAsync(manual: true, cancel.Token);
        await WaitForRequestAsync();

        await cancel.CancelAsync();

        Assert.Equal(UpdateCheckStatus.Failed, (await check.WaitAsync(TimeSpan.FromMilliseconds(200), Ct)).Status);
    }

    [Fact]
    public async Task NewSettings_SurviveAReload_AndUpdateDoesNotRollBackAnotherSave()
    {
        var at = _world.Time.GetUtcNow();
        await _world.Settings.SaveAsync(_world.Settings.Current with { CheckUpdatesAutomatically = false, Theme = AppTheme.Light }, Ct);
        await _world.Settings.UpdateAsync(s => s with { LastUpdateCheckUtc = at, SkippedUpdateVersion = "2.0.0" }, Ct);

        var loaded = await _world.Settings.LoadAsync(Ct);

        Assert.False(loaded.CheckUpdatesAutomatically);
        Assert.Equal(AppTheme.Light, loaded.Theme);
        Assert.Equal(at, loaded.LastUpdateCheckUtc);
        Assert.Equal("2.0.0", loaded.SkippedUpdateVersion);
    }

    [Fact]
    public async Task UnreadableSettingsFile_IsNeverOverwrittenByABackgroundChange()
    {
        const string path = @"C:\ProgramData\Uninstaller\settings.json";
        await _world.Settings.SaveAsync(_world.Settings.Current with { Theme = AppTheme.Light }, Ct);
        var before = _world.Fs.ReadAllBytes(path);
        _world.Fs.InjectFault(FakeFileSystemOperation.ReadAllBytes, path, IoErrorKind.Busy);
        await _world.Settings.LoadAsync(Ct);

        var result = await _world.Settings.UpdateAsync(s => s with { LastUpdateCheckUtc = _world.Time.GetUtcNow() }, Ct);

        Assert.Equal(SettingsSaveResult.WriteFailed, result);
        Assert.Equal(before, _world.Fs.ReadAllBytes(path));
    }

    private async Task WaitForRequestAsync()
    {
        while (_world.Transport.Requests.Count == 0)
        {
            await Task.Delay(5, Ct);
        }

        await Task.Delay(50, Ct); // the body read is pending
    }
}
