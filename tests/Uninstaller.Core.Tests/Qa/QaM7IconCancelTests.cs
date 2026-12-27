using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>BUG-M7-06 (F-021 AC-10): a request that already waits for a slot and is cancelled must never extract. Fake extractor (S-17).</summary>
public sealed class QaM7IconCancelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Bug", "BUG-M7-06")]
    public async Task AQueuedRequestCancelledFromAPoolThread_NeverExtracts()
    {
        var system = FakeSystem.CreateDefault("u");
        var extractor = new FakeIconExtractor();
        var service = new ProgramIconService(
            new IconSourceResolver(new Core.Paths.PathNormalizer(system.Environment, system.FileSystem), system.Environment, system.FileSystem),
            extractor, new ListLogger<ProgramIconService>(), parallelism: 1);
        ProgramData Program(string path)
        {
            system.FileSystem.AddFile(path);
            return new ProgramData { DisplayIcon = new RegText(path, false) };
        }

        extractor.Hold();
        var busy = service.GetAsync(Program(@"C:\Apps\busy.exe"), 36, Ct);
        while (extractor.Started == 0)
        {
            await Task.Delay(5, Ct);
        }

        using var cts = new CancellationTokenSource();
        var gone = service.GetAsync(Program(@"C:\Apps\gone.exe"), 36, cts.Token);
        await Task.Delay(300, Ct); // long enough to be queued behind the held slot
        await Task.Run(cts.Cancel, Ct); // no SynchronizationContext on the cancelling thread
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        extractor.Release();
        await busy;
        await Task.Delay(300, Ct); // a wrongly kept extraction would have started by now

        Assert.Equal([@"C:\Apps\busy.exe"], extractor.Calls.Select(c => c.Path));
    }
}
