using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-036-01 (F-036 FR-4/FR-6): re-check, reset and restore of an extension whose ProgID no longer exists.</summary>
public sealed class DanglingAssociationRemovalTests
{
    private const string Classes = @"Software\Classes";
    private const string Extension = Classes + @"\.canvas";
    private const string ProgId = "Discord Canvas";

    private readonly RemovalFixture _f = new();

    public DanglingAssociationRemovalTests() =>
        _f.Registry.AddValue(Cu, View, Extension, string.Empty, RegistryValue.String(ProgId)).AddKey(Cu, View, Extension + @"\OpenWithProgids");

    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private Finding Reset(bool insideRoot = false)
    {
        // An exe that is no anchor is proved by the Full root it lies in (Root + ReferencedPaths).
        KeyValuePair<string, string>[] binding = insideRoot
            ? [new(EvidenceDataKeys.Root, App), new(EvidenceDataKeys.ReferencedPaths, App + @"\bin\viewer.exe")]
            : [new(EvidenceDataKeys.Exe, Exe)];
        var evidence = new Evidence(EvidenceKind.AssociationHandler, Confidence.High, _f.Targets.Primary.Program, "proof",
            [.. binding, new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
                new(EvidenceDataKeys.ProgId, ProgId), new(EvidenceDataKeys.RemovedProgId, "1")]);
        return Finding.Create(new Candidate(new AssociationResetTarget(_f.World.Key(@"HKCU\" + Extension), ProgId),
            FindingGroup.Associations, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Task<RemovalSummary> Run(bool insideRoot = false) =>
        _f.Executor().ExecuteAsync(new(_f.Targets, [Reset(insideRoot)]), Index(), cancellationToken: Ct);

    [Fact]
    public async Task S14_ExeProvedByTheRootItLiesIn_IsReset()
    {
        Assert.Equal(RemovalStatus.Quarantined, Assert.Single((await Run(insideRoot: true)).Items).Status);
        Assert.Null(Default());
    }

    [Fact]
    public async Task RestoreRefused_WhenTheOtherScopeGotAHandlerSince()
    {
        await Run();
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"SOFTWARE\Classes\.canvas", string.Empty, RegistryValue.String("Other.Canvas"));

        Assert.Equal(RestoreStatus.Rejected, (await RestoreAsync()).Outcome.Status);
        Assert.Null(Default());
    }

    private async Task<RestoreItemResultList> RestoreAsync()
    {
        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;
        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);
        return new(Assert.Single(restored.Items).Outcome);
    }

    private sealed record RestoreItemResultList(RestoreOutcome Outcome);

    private RegistryValue? Default() => _f.Registry.GetValue(Cu, View, Extension, string.Empty);

    [Fact]
    public async Task S12_ResetAndRestore_TheKeyAndOpenWithProgidsStay()
    {
        var summary = await Run();

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(summary.Items).Status);
        Assert.Null(Default());
        Assert.True(_f.Registry.KeyExists(Cu, View, Extension + @"\OpenWithProgids"));

        Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Outcome.Status);
        Assert.Equal(RegistryValue.String(ProgId), Default());
    }

    [Fact]
    public async Task S14_TheProgIdCameBack_NothingIsReset()
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\{ProgId}\shell\open\command", string.Empty, RegistryValue.String(@"""C:\Other\o.exe"""));

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (item.Status, item.ReasonCode));
        Assert.Equal(RegistryValue.String(ProgId), Default());
    }

    [Fact]
    public async Task S14_TheOtherScopeGotAHandler_NothingIsReset()
    {
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"SOFTWARE\Classes\.canvas", string.Empty, RegistryValue.String("Other.Canvas"));

        Assert.Equal(RemovalStatus.Skipped, Assert.Single((await Run()).Items).Status);
        Assert.Equal(RegistryValue.String(ProgId), Default());
    }

    [Fact]
    public async Task RestoreRefused_WhenAForeignProgramRegisteredTheSameProgIdSince()
    {
        await Run();
        _f.Registry.AddValue(Cu, View, $@"{Classes}\{ProgId}\shell\open\command", string.Empty, RegistryValue.String(@"""C:\Other\o.exe"""));

        Assert.Equal(RestoreStatus.Rejected, (await RestoreAsync()).Outcome.Status);
        Assert.Null(Default());
    }
}
