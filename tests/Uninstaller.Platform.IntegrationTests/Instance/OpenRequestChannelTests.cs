using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Instance;

namespace Uninstaller.Platform.IntegrationTests.Instance;

/// <summary>F-078 FR-3: the message format and a real named pipe with a unique name per test; no files, no registry (S-17).</summary>
public sealed class OpenRequestChannelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Codec_RoundTrip_AndRefusesBadMessages()
    {
        var message = OpenRequestCodec.Encode(@"C:\Программы\a.exe")!;
        Assert.Equal(@"C:\Программы\a.exe", await OpenRequestCodec.ReadAsync(new MemoryStream(message), Ct));

        Assert.Null(await OpenRequestCodec.ReadAsync(new MemoryStream([2, 1, 0, 0, 0, 65]), Ct)); // version
        Assert.Null(await OpenRequestCodec.ReadAsync(new MemoryStream([1, 0xFF, 0xFF, 0xFF, 0x7F]), Ct)); // length over the limit
        Assert.Null(await OpenRequestCodec.ReadAsync(new MemoryStream([1, 0xFF, 0xFF, 0xFF, 0xFF]), Ct)); // negative
        Assert.Null(await OpenRequestCodec.ReadAsync(new MemoryStream([1, 1, 0, 0, 0, 0xFF]), Ct)); // not UTF-8
        await Assert.ThrowsAsync<EndOfStreamException>(() => OpenRequestCodec.ReadAsync(new MemoryStream(message[..^1]), Ct));
        Assert.Null(OpenRequestCodec.Encode("C:\\\uD800.exe"));
    }

    [Fact]
    public void SecondInstance_DeliversThePath_BeforeAndAfterTheSubscription()
    {
        var suffix = "." + Guid.NewGuid().ToString("N");
        using var first = new NamedSingleInstance(suffix);
        using var second = new NamedSingleInstance(suffix);
        Assert.Equal(SingleInstanceState.First, first.Acquire());
        Assert.Null(first.ChannelFailure);
        Assert.Equal(SingleInstanceState.ActivatedExisting, second.Acquire());

        Assert.True(second.TrySendOpenRequest(@"C:\early.exe"));
        using var received = new System.Collections.Concurrent.BlockingCollection<string>();
        first.ReceiveOpenRequests(received.Add);
        Assert.True(received.TryTake(out var early, 10_000, Ct));
        Assert.Equal(@"C:\early.exe", early);

        Assert.True(second.TrySendOpenRequest(@"C:\late.exe"));
        Assert.True(received.TryTake(out var late, 10_000, Ct));
        Assert.Equal(@"C:\late.exe", late);
    }
}
