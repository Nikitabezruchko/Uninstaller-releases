using NSubstitute;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Tests.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-054 FR-8, FR-13 (P-19 decision 3): the fresh snapshot is taken once the sources are read; fail-closed.</summary>
public sealed class ProgramCatalogRefreshTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProgramCatalogRefresh Refresh(CatalogRig rig) => new(rig.Catalog, new ListLogger<ProgramCatalogRefresh>());

    [Fact]
    public async Task LoadedSources_ReturnsSnapshotWithoutWaitingForEnrichers()
    {
        var source = new FakeProgramSource("registry") { Records = [CatalogRig.Rec("a", new ProgramData { DisplayName = "A" })] };
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enricher = Substitute.For<IProgramEnricher>();
        enricher.Id.Returns("slow");
        var sizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        enricher.EnrichAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<IPatchSink>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            sizing.TrySetResult();
            return hold.Task;
        });
        var owner = Substitute.For<IProgramEnricher>();
        owner.Id.Returns("owners");
        owner.AffectsOwnership.Returns(true);
        var reads = 0;
        owner.EnrichAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<IPatchSink>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var location = new RegText($@"C:\App{++reads}", false);
            var id = call.Arg<CatalogSnapshot>().Programs.Single().Id;
            call.Arg<IPatchSink>().Submit([new ProgramPatch(id, data => data with { InstallLocation = location })]);
            return Task.CompletedTask;
        });
        var rig = new CatalogRig([source], [owner, enricher]);

        var background = rig.Catalog.LoadAsync(Ct);
        await sizing.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        try
        {
            var snapshot = await Refresh(rig).RefreshAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("a", Assert.Single(snapshot.Programs).Id.Value);
            source.Records = [CatalogRig.Rec("b", new ProgramData { DisplayName = "B" })];
            var fresh = await Refresh(rig).RefreshAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("b", Assert.Single(fresh.Programs).Id.Value);
            Assert.Equal(new RegText(@"C:\App3", false), fresh.Programs.Single().Data.InstallLocation);
            Assert.False(background.IsCompleted);
        }
        finally
        {
            hold.SetResult();
            await background;
        }
    }

    [Theory]
    [InlineData(SourceState.Failed)]
    [InlineData(SourceState.Partial)]
    public async Task SourceNotLoaded_Throws(SourceState state)
    {
        var good = new FakeProgramSource("registry") { Records = [CatalogRig.Rec("a", new ProgramData { DisplayName = "A" })] };
        var bad = new FakeProgramSource("store") { Status = new SourceStatus(state, "x") };
        if (state == SourceState.Failed)
        {
            bad.Failure = new InvalidOperationException("down");
        }

        await Assert.ThrowsAsync<CatalogRefreshException>(() => Refresh(new CatalogRig([good, bad])).RefreshAsync(Ct));
    }

    [Fact]
    public async Task NoSources_Throws() =>
        await Assert.ThrowsAsync<CatalogRefreshException>(() => Refresh(new CatalogRig()).RefreshAsync(Ct));

    [Fact]
    public async Task Cancelled_Throws()
    {
        var source = new FakeProgramSource("registry");
        source.Hold();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = Refresh(new CatalogRig([source])).RefreshAsync(cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        source.Release();
    }
}
