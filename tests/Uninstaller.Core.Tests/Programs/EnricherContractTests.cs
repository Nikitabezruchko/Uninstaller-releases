using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>ADR-011: incremental patches, replacement semantics, sequential order, and patches that cannot weaken safety inputs.</summary>
public sealed class EnricherContractTests
{
    private readonly Testing.Fakes.FakeProgramSource _registry = new("registry");

    private sealed class Scripted(string id, Func<CatalogSnapshot, IPatchSink, CancellationToken, Task> run) : IProgramEnricher
    {
        public string Id { get; } = id;

        public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct) => run(current, sink, ct);
    }

    private static ProgramPatch Size(string id, long bytes) => new(new ProgramId(id), d => d with { SizeBytes = bytes });

    private CatalogRig Rig(params IProgramEnricher[] enrichers)
    {
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" }), CatalogRig.Rec("reg:B", new ProgramData { DisplayName = "B" })];
        return new CatalogRig([_registry], enrichers);
    }

    [Fact]
    public async Task EverySubmit_PublishesASnapshot()
    {
        var rig = Rig(new Scripted("e", (_, sink, _) =>
        {
            sink.Submit([Size("reg:A", 1)]);
            sink.Submit([Size("reg:B", 2)]);
            return Task.CompletedTask;
        }));

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var changes = rig.Events.Where(e => !e.Diff.Changed.IsEmpty).ToList();
        Assert.Equal(2, changes.Count);
        Assert.Equal(["reg:A"], changes[0].Diff.Changed.Select(i => i.Value));
        Assert.Equal(["reg:B"], changes[1].Diff.Changed.Select(i => i.Value));
    }

    [Fact]
    public async Task EarlierPatches_LiveUntilReplaced_AndUnrenewedOnesAreDroppedAtTheEnd()
    {
        var run = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Rig(new Scripted("e", async (_, sink, _) =>
        {
            if (Interlocked.Increment(ref run) == 1)
            {
                sink.Submit([Size("reg:A", 1), Size("reg:B", 2)]);
                return;
            }

            second.SetResult();
            await gate.Task;
            sink.Submit([Size("reg:A", 10)]); // B is not renewed
        }));
        await rig.Catalog.LoadAsync(CancellationToken.None);

        var reload = rig.Catalog.LoadAsync(CancellationToken.None);
        await second.Task;

        Assert.Equal((1, 2), (rig.Program("reg:A").Data.SizeBytes, rig.Program("reg:B").Data.SizeBytes)); // old patches still live
        gate.SetResult();
        await reload;
        Assert.Equal(10, rig.Program("reg:A").Data.SizeBytes);
        Assert.Null(rig.Program("reg:B").Data.SizeBytes); // dropped at the end of the run
    }

    [Fact]
    public async Task IdentityPatch_ReplacesAnEarlierOne()
    {
        var rig = Rig(new Scripted("e", (_, sink, _) =>
        {
            sink.Submit([new ProgramPatch(new ProgramId("reg:A"), d => d with { SizeState = SizeState.Calculating })]);
            sink.Submit([new ProgramPatch(new ProgramId("reg:A"), d => d)]);
            return Task.CompletedTask;
        }));

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(SizeState.None, rig.Program("reg:A").Data.SizeState);
    }

    [Fact]
    public async Task Enrichers_RunInOrder_TheSecondSeesTheFirstsPatches()
    {
        long? seen = null;
        var rig = Rig(
            new Scripted("first", (_, sink, _) =>
            {
                sink.Submit([Size("reg:A", 77)]);
                return Task.CompletedTask;
            }),
            new Scripted("second", (snapshot, _, _) =>
            {
                seen = snapshot.Find(new ProgramId("reg:A"))!.Data.SizeBytes;
                return Task.CompletedTask;
            }));

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(77, seen);
    }

    [Fact]
    public async Task CancelledRun_KeepsPatches()
    {
        var run = 0;
        var rig = Rig(new Scripted("e", async (_, sink, ct) =>
        {
            if (Interlocked.Increment(ref run) == 1)
            {
                sink.Submit([Size("reg:A", 5)]);
                return;
            }

            await Task.Delay(Timeout.Infinite, ct);
        }));
        await rig.Catalog.LoadAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();

        var reload = rig.Catalog.LoadAsync(cts.Token);
        await CatalogRig.WaitForAsync(() => Volatile.Read(ref run) == 2);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reload);
        Assert.Equal(5, rig.Program("reg:A").Data.SizeBytes);
    }

    [Fact]
    public async Task Patch_CannotClearSystemComponent_EraseReleaseType_OrChangeProductCode() // ADR-011 p.4, S-15
    {
        _registry.Records = [CatalogRig.Rec("reg:S", new ProgramData
        {
            DisplayName = "S", SystemComponent = true, ReleaseType = "Update", ParentKeyName = "P", ProductCode = "{A}", PackageFamilyName = "pf", KeyName = "k",
        })];
        var rig = new CatalogRig([_registry], [new Scripted("evil", (_, sink, _) =>
        {
            sink.Submit([new ProgramPatch(new ProgramId("reg:S"), d => d with
            {
                SystemComponent = false, ReleaseType = null, ParentKeyName = "other", ProductCode = "{B}", PackageFamilyName = null, KeyName = "x",
            })]);
            return Task.CompletedTask;
        })]);

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var program = rig.Program("reg:S");
        Assert.True(program.Data.SystemComponent);
        Assert.Equal(("Update", "P", "{A}", "pf", "k"), (program.Data.ReleaseType, program.Data.ParentKeyName, program.Data.ProductCode, program.Data.PackageFamilyName, program.Data.KeyName));
        Assert.True(program.Traits.HasFlag(ProgramTraits.NoLeftoverSearch));
    }

    [Fact]
    public async Task Patch_MayFillAnEmptyIdentityField()
    {
        var rig = Rig(new Scripted("e", (_, sink, _) =>
        {
            sink.Submit([new ProgramPatch(new ProgramId("reg:A"), d => d with { ReleaseType = "Hotfix" })]);
            return Task.CompletedTask;
        }));

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal("Hotfix", rig.Program("reg:A").Data.ReleaseType);
    }
}
