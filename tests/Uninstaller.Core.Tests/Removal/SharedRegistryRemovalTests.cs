using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-031 FR-2/FR-3/FR-4/FR-7 on the real executor with fakes (S-17): order, re-check and "stays in place" outcomes.</summary>
public sealed class SharedRegistryRemovalTests
{
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const string SharedDlls = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
    private const string Mui = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    private const string Entry = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Discord.exe";

    private readonly RemovalFixture _f = new();

    private Finding Value(string hive, string subKey, string name, EvidenceKind kind, params (string Key, string Value)[] data)
    {
        var evidence = new Evidence(kind, Confidence.High, _f.Targets.Primary.Program, $@"{hive}\{subKey}",
            data.Select(d => new KeyValuePair<string, string>(d.Key, d.Value)));
        var target = new RegistryValueTarget(_f.World.Key($@"{hive}\{subKey}"), name);
        return Finding.Create(new Candidate(target, FindingGroup.Registry, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Finding Counter(string name = Exe) => Value("HKLM", SharedDlls, name, EvidenceKind.ValueReferencesProgramExe,
        (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, name), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName));

    private Finding Main() => Value("HKLM", Entry, "", EvidenceKind.ValueReferencesProgramExe,
        (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, ""));

    private Finding PathValue() => Value("HKLM", Entry, "Path", EvidenceKind.ValueReferencesInstallRoot,
        (EvidenceDataKeys.Root, App), (EvidenceDataKeys.ValueName, "Path"), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingAll));

    private ForeignInstallIndex FullRootIndex()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]),
            new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private Task<RemovalSummary> Run(ForeignInstallIndex? index, params Finding[] items) =>
        _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), index ?? _f.Index, cancellationToken: Ct);

    private async Task<RemovalSummary> RunUnchanged(ForeignInstallIndex? index, params Finding[] items)
    {
        var before = _f.World.Mutations.All.Count;
        var result = await Run(index, items);
        Assert.Equal(before, _f.World.Mutations.All.Count);
        return result;
    }

    private RegistryValue? Read(string subKey, string name) => _f.Registry.GetValue(Lm, View, subKey, name);

    [Theory]
    [InlineData("missing")]
    [InlineData("reappeared")]
    [InlineData("unreadable")]
    [InlineData("afterBackup")]
    public async Task Layers_OnlyOwnValueOfAnAbsentExeMovesAndCanBeRestored(string state)
    {
        const string layers = SharedRegistryLocations.CompatibilityLayersContainer;
        const string other = @"C:\Program Files\Other\other.exe";
        _f.Registry.AddValue(Cu, View, layers, Exe, RegistryValue.String("~ WIN7RTM"))
            .AddValue(Cu, View, layers, other, RegistryValue.String("~ RUNASADMIN"));
        if (state == "reappeared") _f.Fs.AddFile(Exe);
        if (state == "unreadable") _f.Fs.InjectFault(FakeFileSystemOperation.GetQuarantineSource, Exe, IoErrorKind.AccessDenied, times: 20);
        if (state == "afterBackup")
        {
            _f.Fs.OnOperation = (operation, path) =>
            {
                if (operation == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".reg", StringComparison.OrdinalIgnoreCase))
                {
                    _f.Fs.AddFile(Exe);
                }
            };
        }

        var finding = Value("HKCU", layers, Exe, EvidenceKind.ValueReferencesProgramExe,
            (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, Exe), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName));
        var summary = await Run(null, finding);

        Assert.NotNull(_f.Registry.GetValue(Cu, View, layers, other));
        if (state != "missing")
        {
            Assert.Equal(RemovalStatus.Skipped, Assert.Single(summary.Items).Status);
            Assert.NotNull(_f.Registry.GetValue(Cu, View, layers, Exe));
            return;
        }

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(summary.Items).Status);
        Assert.Null(_f.Registry.GetValue(Cu, View, layers, Exe));
        var quarantine = _f.World.CreateStore();
        var operation = Assert.Single(await quarantine.EnumerateAsync(Ct)).OperationId;
        using var restore = new RestoreExecutor(quarantine, [new RegistryRemovalHandler()], _f.World.Journal, (_, _) => Task.FromResult<ForeignInstallIndex?>(null));
        var result = await restore.RestoreAsync(new(operation), cancellationToken: Ct);
        Assert.Equal(RestoreStatus.Restored, Assert.Single(result.Items).Outcome.Status);
        Assert.Equal("~ WIN7RTM", Assert.IsType<RegistryStringValue>(_f.Registry.GetValue(Cu, View, layers, Exe)).Value);
    }

    [Fact]
    public async Task AC02_SharedDll_CounterStaysWhileFileExists_GoesToQuarantineAfterTheFile()
    {
        _f.Fs.AddFile(Exe);
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1));

        var stays = await Run(null, Counter());

        Assert.Equal("S-09", Assert.Single(stays.Items).ReasonCode);
        Assert.NotNull(Read(SharedDlls, Exe));

        // The value is listed BEFORE the file, but runs after it: the file's own S-09 check still sees the counter (1).
        var both = await Run(null, Counter(), _f.File(Exe));

        Assert.All(both.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Null(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC02_SharedDll_CounterGrewOrOtherRegistrationOrNotANumber_StaysInPlace()
    {
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(2));
        Assert.Equal("S-09", Assert.Single((await RunUnchanged(null, Counter())).Items).ReasonCode);

        _f.Registry.SetValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1));
        _f.Registry.AddValue(Lm, RegistryView.Registry32, SharedDlls, Exe, RegistryValue.DWord(1));
        Assert.Equal("S-09", Assert.Single((await RunUnchanged(null, Counter())).Items).ReasonCode);

        _f.Registry.DeleteValue(Lm, RegistryView.Registry32, SharedDlls, Exe);
        _f.Registry.SetValue(Lm, View, SharedDlls, Exe, RegistryValue.String("1"));
        Assert.Equal("S-09", Assert.Single((await RunUnchanged(null, Counter())).Items).ReasonCode);

        Assert.NotNull(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC02_SharedDll_FileAlreadyGone_CounterGoesToQuarantine()
    {
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1));

        var result = await Run(null, Counter());

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Null(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC01_AppPaths_PathGoesBeforeTheDefaultValue_AndOnlyWhileTheExeIsOwn()
    {
        _f.Registry.AddValue(Lm, View, Entry, "", RegistryValue.String(Exe)).AddValue(Lm, View, Entry, "Path", RegistryValue.String(App));

        // Listed in the "wrong" order: the executor still moves "Path" first, otherwise it would find no own exe beside it.
        var ok = await Run(FullRootIndex(), Main(), PathValue());

        Assert.All(ok.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Null(Read(Entry, "Path"));
        Assert.Null(Read(Entry, ""));
    }

    [Fact]
    public async Task AC06_AppPaths_RedirectedToAnotherProgram_NothingIsMoved()
    {
        _f.Registry.AddValue(Lm, View, Entry, "", RegistryValue.String(@"C:\Program Files\Other\Discord.exe"))
            .AddValue(Lm, View, Entry, "Path", RegistryValue.String(App));

        var result = await Run(FullRootIndex(), PathValue(), Main());

        Assert.Equal(["ObjectChanged", "S-08"], result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task AC06_AppPaths_PathNowPointsOutsideTheRoot_Skipped_AndClosedAccessIsNotAMove()
    {
        _f.Registry.AddValue(Lm, View, Entry, "", RegistryValue.String(Exe)).AddValue(Lm, View, Entry, "Path", RegistryValue.String($@"{App};C:\Program Files\Other"));

        Assert.Equal("S-08", Assert.Single((await RunUnchanged(FullRootIndex(), PathValue())).Items).ReasonCode);

        _f.Registry.SetValue(Lm, View, Entry, "Path", RegistryValue.String(App));
        _f.Registry.DenyAccess(Lm, View, Entry);
        var denied = Assert.Single((await RunUnchanged(FullRootIndex(), PathValue())).Items);

        Assert.NotEqual(RemovalStatus.Quarantined, denied.Status);
    }

    [Fact]
    public async Task AC01_MuiCache_NameBoundToTheExe_GoesToQuarantine_ForeignNameIsRefused()
    {
        var own = Exe + ".FriendlyAppName";
        var foreign = @"C:\Program Files\Other\x.exe.FriendlyAppName";
        _f.Registry.AddValue(Cu, View, Mui, own, RegistryValue.String("Discord")).AddValue(Cu, View, Mui, foreign, RegistryValue.String("Other"));
        Finding Cache(string name) => Value("HKCU", Mui, name, EvidenceKind.ValueReferencesProgramExe,
            (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, name), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName));

        var result = await Run(null, Cache(foreign), Cache(own));

        Assert.Equal([RemovalStatus.Skipped, RemovalStatus.Quarantined], result.Items.Select(i => i.Status));
        Assert.NotNull(_f.Registry.GetValue(Cu, View, Mui, foreign));
        Assert.Null(_f.Registry.GetValue(Cu, View, Mui, own));
    }

    [Fact]
    public async Task P106_CompatibilityStore_OnlyTheOwnValueGoes_KeyAndNeighboursStay_RestoreReturnsTheBytes()
    {
        const string store = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
        const string foreign = @"C:\Program Files\Other\x.exe";
        byte[] mark = [0x53, 0x41, 0x43, 0x50, 1, 0, 0, 0, 0xFF];
        _f.Registry.AddValue(Cu, View, store, Exe, RegistryValue.Binary(mark)).AddValue(Cu, View, store, foreign, RegistryValue.Binary([7]));
        var before = _f.Registry.GetValueBytes(Cu, View, store, Exe)!;
        Finding Entry(string name) => Value("HKCU", store, name, EvidenceKind.ValueReferencesProgramExe,
            (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, name), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName));

        var result = await Run(null, Entry(foreign), Entry(Exe));

        Assert.Equal([RemovalStatus.Skipped, RemovalStatus.Quarantined], result.Items.Select(i => i.Status));
        Assert.Null(_f.Registry.GetValueBytes(Cu, View, store, Exe));
        Assert.NotNull(_f.Registry.GetValueBytes(Cu, View, store, foreign));

        var quarantine = _f.World.CreateStore();
        var operation = Assert.Single(await quarantine.EnumerateAsync(Ct)).OperationId;
        using var restore = new RestoreExecutor(quarantine, [new RegistryRemovalHandler()], _f.World.Journal, (_, _) => Task.FromResult<ForeignInstallIndex?>(null));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        var after = _f.Registry.GetValueBytes(Cu, View, store, Exe)!;
        Assert.Equal(before.TypeCode, after.TypeCode);
        Assert.Equal(before.Data.ToArray(), after.Data.ToArray());
    }

    [Fact]
    public async Task AC03_AppPathsEntryReplacedByALinkAfterTheScan_ValueUntouchedTargetUntouched()
    {
        const string elsewhere = @"SOFTWARE\Elsewhere";
        _f.Registry.AddValue(Lm, View, Entry, "", RegistryValue.String(Exe)).AddValue(Lm, View, elsewhere, "", RegistryValue.String(Exe));
        var finding = Main();
        _f.Registry.ReplaceWithLink(Lm, View, Entry, @"\REGISTRY\MACHINE\SOFTWARE\Elsewhere");

        var result = await RunUnchanged(null, finding);

        Assert.NotEqual(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(Exe, ((RegistryStringValue)Read(elsewhere, "")!).Value);
    }

    [Fact]
    public async Task AC04_SharedDll_FileBehindAJunction_CounterStaysBecauseTheLinkCannotBeFollowed()
    {
        var behind = App + @"\lnk\Discord.dll";
        _f.Fs.AddFile(@"C:\Windows\System32\Discord.dll").AddJunction(App + @"\lnk", @"C:\Windows\System32");
        _f.Registry.AddValue(Lm, View, SharedDlls, behind, RegistryValue.DWord(1));
        var finding = Value("HKLM", SharedDlls, behind, EvidenceKind.ValueReferencesInstallRoot,
            (EvidenceDataKeys.Root, App), (EvidenceDataKeys.ValueName, behind), (EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName));

        var result = await RunUnchanged(FullRootIndex(), finding);

        Assert.Equal("CheckFailed", Assert.Single(result.Items).ReasonCode);
        Assert.NotNull(Read(SharedDlls, behind));
    }

    [Fact]
    public async Task AC02_SharedDll_FileMoveFailed_CounterStaysInPlace()
    {
        _f.Fs.AddFile(Exe).MarkBusy(Exe);
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1));

        var result = await Run(null, Counter(), _f.File(Exe));

        Assert.NotEqual(RemovalStatus.Quarantined, result.Items[1].Status);
        Assert.Equal("S-09", result.Items[0].ReasonCode);
        Assert.True(_f.Fs.Exists(Exe));
        Assert.NotNull(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC02_SharedDll_ForeignInstallerClientOrUnreadableInstallerData_CounterStays()
    {
        const string components = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Components";
        const string packed = "0A1B2C3D4E5F60718293A4B5C6D7E8F9";
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1))
            .AddValue(Lm, View, $@"{components}\{packed}", packed, RegistryValue.String(Exe));
        Assert.Equal("S-09", Assert.Single((await RunUnchanged(null, Counter())).Items).ReasonCode);

        _f.Registry.DeleteKeyTree(Lm, View, components);
        _f.Registry.AddKey(Lm, View, components).DenyAccess(Lm, View, components);
        Assert.Equal("S-09", Assert.Single((await RunUnchanged(null, Counter())).Items).ReasonCode);
        Assert.NotNull(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC02_SharedDll_SameFileUnderAnotherSpelling_CounterStays()
    {
        _f.Fs.AddDirectory(App).AddShortName(App, "DISCOR~1");
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1))
            .AddValue(Lm, View, SharedDlls, @"C:\Users\u\AppData\Roaming\DISCOR~1\Discord.exe", RegistryValue.DWord(1));

        var result = await RunUnchanged(null, Counter());

        Assert.Equal("S-09", Assert.Single(result.Items).ReasonCode);
        Assert.NotNull(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC02_SharedDll_FoundByF030WithoutBinding_StillRefused()
    {
        _f.Registry.AddValue(Lm, View, SharedDlls, Exe, RegistryValue.DWord(1));
        var legacy = Value("HKLM", SharedDlls, Exe, EvidenceKind.ValueReferencesProgramExe,
            (EvidenceDataKeys.Exe, Exe), (EvidenceDataKeys.ValueName, Exe));

        var result = await RunUnchanged(null, legacy);

        Assert.Equal(RemovalStatus.Skipped, Assert.Single(result.Items).Status);
        Assert.NotNull(Read(SharedDlls, Exe));
    }

    [Fact]
    public async Task AC03_KeyReplacedByALinkAfterTheScan_NoTransitionNoDeletion()
    {
        const string elsewhere = @"SOFTWARE\Elsewhere";
        _f.Registry.AddValue(Lm, View, elsewhere, "keep", RegistryValue.String("x")).AddKey(Cu, View, Key);
        var finding = _f.Reg();
        _f.Registry.ReplaceWithLink(Cu, View, Key, @"\REGISTRY\MACHINE\SOFTWARE\Elsewhere");

        var result = await Run(null, finding);

        Assert.Equal("S-04", Assert.Single(result.Items).ReasonCode);
        Assert.NotNull(Read(elsewhere, "keep"));
        Assert.True(_f.World.Mutations.IsEmpty);
    }
}
