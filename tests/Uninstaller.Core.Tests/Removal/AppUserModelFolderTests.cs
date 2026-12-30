using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Contents;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-96 (F-029 FR-1d): the data folder named as the AppUserModelID of the program's shortcut - search, removal, re-check and
/// "remove again".</summary>
public sealed class AppUserModelFolderTests
{
    private const string Id = "app.zorbix.viewer";
    private const string App = @"C:\Program Files\Zorbix";
    private const string Exe = App + @"\Zorbix.exe";
    private const string Local = @"C:\Users\u\AppData\Local";
    private const string Roaming = @"C:\Users\u\AppData\Roaming";
    private const string Data = Local + @"\" + Id;
    private const string Menu = Roaming + @"\Microsoft\Windows\Start Menu\Programs";
    private const string Shortcut = Menu + @"\Zorbix.lnk";

    // Each file or folder shares one word with a neighbour.
    private static readonly string[] Contents = [Data + @"\EBWebView\Default\Storage\a.bin", Data + @"\EBWebView\Quillon.log", Data + @"\session\layout.json", Data + @"\zorbix\zorbix.db"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly QuarantineWorld _w = new();
    private readonly PathNormalizer _normalizer;
    private readonly List<InstalledProgram> _programs = [];

    public AppUserModelFolderTests()
    {
        _normalizer = new(_w.System.Environment, _w.Fs);
        Add("z", "Zorbix", App, Exe);
        Add("q", "Quillon Storage Library", @"C:\Program Files\Quillon", null);
        _w.Fs.AddFile(Exe);
        _w.Fs.AddDirectory(@"C:\Program Files\Quillon");
        foreach (var file in Contents)
        {
            _w.Fs.AddFile(file);
        }

        // The places of shortcuts which every Windows has (a missing one is a place which was not read).
        _w.Fs.AddDirectory(Menu).AddDirectory(@"C:\ProgramData\Microsoft\Windows\Start Menu")
            .AddDirectory(@"C:\Users\u\Desktop").AddDirectory(@"C:\Users\Public\Desktop");
    }

    private void Add(string id, string name, string location, string? icon, string? publisher = null)
    {
        var data = new ProgramData
        {
            DisplayName = name,
            Publisher = publisher,
            InstallLocation = new(location, false),
            DisplayIcon = icon is null ? null : new(icon, false),
            KeyName = id,
        };
        _programs.Add(new(new ProgramId(id), name, "registry", data, [], ProgramTraits.None, InstallPathState.Present));
    }

    private CatalogSnapshot Snapshot(params string[] without) =>
        new(1, [.. _programs.Where(p => !without.Contains(p.Id.Value)).OrderBy(p => p.Id.Value, StringComparer.Ordinal)],
            ImmutableDictionary<string, SourceStatus>.Empty);

    private void Lnk(string path, string target, string id = Id) => _w.Fs.AddFile(path, ShortcutBytes.Build(target, appIds: id));

    private AnchorService Anchors => new(_normalizer, _w.System.Environment, _w.Fs, _w.System.Registry, new FakePackageManager(), _w.Settings,
        [new AppUserModelAnchorContributor(_w.System.Environment, _w.Fs, _normalizer, new ListLogger<AppUserModelAnchorContributor>()),
            .. _contributors],
        new ListLogger<AnchorService>());

    private readonly List<IAnchorContributor> _contributors = [];

    /// <summary>Anchors before the uninstall; the uninstaller then removes the program and its shortcut; then the search.</summary>
    private async Task<(RemovalTargets Targets, ForeignInstallIndex Index, ScanResult Result)> SearchAsync(Action? afterUninstall = null,
        string[]? additional = null, bool uninstall = true)
    {
        var targets = await Anchors.CaptureTargetsAsync(Snapshot(), new ProgramId("z"), [.. (additional ?? []).Select(a => new ProgramId(a))], Ct);
        if (uninstall) // false: the uninstaller leaves the program folder and the shortcut
        {
            _w.Fs.RemoveByAnotherProcess(App);
            _w.Fs.RemoveByAnotherProcess(Shortcut);
        }

        afterUninstall?.Invoke();
        var index = await Anchors.BuildIndexAsync(Snapshot(), targets, Ct);
        var scanner = new LeftoverScanner(
            [new FileLeftoverProvider(_w.System.Environment, _w.Fs, _w.System.Registry, _normalizer, new ListLogger<FileLeftoverProvider>()),
                new ShortcutLeftoverProvider(_w.System.Environment, _w.Fs, _normalizer, new ListLogger<ShortcutLeftoverProvider>())],
            _w.Guard, _w.Settings,
            new FolderConsolidator(_w.Fs, _w.System.Registry, _w.System.Environment, _normalizer, new RegistryValuePathReader(_normalizer),
                new ListLogger<FolderConsolidator>()),
            new(1), TimeProvider.System, new ListLogger<LeftoverScanner>());
        return (targets, index, await scanner.ScanAsync(new(targets, index, Snapshot()), null, Ct));
    }

    private static Finding? Found(ScanResult result, string path = Data) => ScanWorld.At(result, path);

    private static bool Proven(ScanResult result) =>
        ScanWorld.All(result).Any(f => f.Evidence.Any(e => e.Kind == EvidenceKind.AppUserModelIdFolder));

    private async Task<Guid> RemoveAsync(RemovalTargets targets, ForeignInstallIndex index, params Finding[] findings)
    {
        var executor = new RemovalExecutor(_w.Fs, _w.System.Registry, _w.System.Environment, _normalizer, _w.Guard, _w.CreateStore(),
            _w.Journal, [new FileRemovalHandler()], new ListLogger<RemovalExecutor>());
        await executor.ExecuteAsync(new(targets, [.. findings]), index, cancellationToken: Ct);
        var records = await _w.CreateStore().EnumerateAsync(Ct);
        return records.Count == 0 ? Guid.Empty : records.OrderBy(r => r.Header!.StartedUtc).Last().OperationId;
    }

    private async Task RestoreAsync(Guid operation)
    {
        using var restore = new RestoreExecutor(_w.CreateStore(), [new FileRemovalHandler()], _w.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var summary = await restore.RestoreAsync(new(operation), cancellationToken: Ct);
        Assert.True(summary.Counts[RestoreStatus.Restored] > 0);
    }

    private async Task<RequarantineSummary> RemoveAgainAsync(Guid operation)
    {
        var catalog = Substitute.For<ICatalogRefresh>();
        catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => Snapshot("z"));
        using var executor = new RequarantineExecutor(_w.CreateStore(), new FakeServiceManager(), new FakeTaskScheduler(), new FakeFirewall(),
            _w.Journal, Anchors, catalog, _normalizer, NullLogger<RequarantineExecutor>.Instance);
        return await executor.RunAsync(new(operation), cancellationToken: Ct);
    }

    private bool Exists(string path) => _w.Fs.GetEntry(path) is not null;

    [Theory] // the real case: the shortcut is gone by the time of the search
    [InlineData(Local)]
    [InlineData(Roaming)]
    public async Task TheFolderOfTheShortcutsId_IsMedium_Ticked_AndTakenWithItsContents(string location)
    {
        var folder = location + @"\" + Id;
        _w.Fs.AddFile(folder + @"\EBWebView\Default\Storage\a.bin");
        Lnk(Shortcut, Exe);

        var (targets, index, result) = await SearchAsync();

        var found = Found(result, folder)!;
        Assert.Equal(Confidence.Medium, found.Confidence);
        Assert.True(found.IsSelectedByDefault);
        Assert.Contains(found.Evidence, e => e.Kind == EvidenceKind.AppUserModelIdFolder);
        await RemoveAsync(targets, index, found);
        Assert.False(Exists(folder));
    }

    [Fact]
    public async Task RemoveRestoreAndRemoveAgain_TakesEveryElement_EveryTime()
    {
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        var operation = await RemoveAsync(targets, index, Found(result)!);
        Assert.All(Contents, f => Assert.False(Exists(f)));

        for (var round = 0; round < 2; round++)
        {
            await RestoreAsync(operation);
            var summary = await RemoveAgainAsync(operation);

            Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.Reason)));
            Assert.All(Contents, f => Assert.False(Exists(f)));
            operation = (await _w.CreateStore().EnumerateAsync(Ct))
                .Single(r => r.CountByState.ContainsKey(Core.Quarantine.QuarantineItemState.InQuarantine)).OperationId;
        }
    }

    [Fact]
    public async Task RemoveAgain_AnotherShortcutTookTheIdSince_KeepsEverything()
    {
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        var operation = await RemoveAsync(targets, index, Found(result)!);
        await RestoreAsync(operation);
        Lnk(Menu + @"\Other.lnk", @"C:\Tools\other.exe");

        var summary = await RemoveAgainAsync(operation);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        // The folders are no longer empty; a subfolder which lost everything is one record (BUG-049-02).
        Assert.Equal(3, summary.Items.Count(i => i.Reason == "S-06"));

        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Fact] // BUG-049-02: the file is deep in a subfolder which went to quarantine as one record
    public async Task RemoveAgain_AProgramInstalledSince_ClaimsAFileDeepInside_ItStays()
    {
        const string Claimed = Data + @"\session\deep\Nimbus.dat";
        _w.Fs.AddFile(Claimed);
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        var operation = await RemoveAsync(targets, index, Found(result)!);
        Assert.False(Exists(Claimed));
        await RestoreAsync(operation);
        Add("n", "Nimbus", @"C:\Program Files\Nimbus", null);
        _w.Fs.AddDirectory(@"C:\Program Files\Nimbus");

        await RemoveAgainAsync(operation);

        Assert.True(Exists(Claimed));
    }

    [Fact]
    public async Task AnotherShortcutTookTheIdAfterTheSearch_NothingIsRemoved()
    {
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        Lnk(Menu + @"\Other.lnk", @"C:\Tools\other.exe");

        await RemoveAsync(targets, index, Found(result)!);

        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Theory]
    [InlineData("otherShortcut")]
    [InlineData("otherShortcutUnknownTarget")]
    [InlineData("exeOutsideTheRoot")]
    [InlineData("notAnExe")]
    [InlineData("junction")]
    [InlineData("foreignRootInside")]
    [InlineData("programNamedAsTheId")]
    [InlineData("placeUnreadable")]
    public async Task AnyDoubt_NoProof(string doubt)
    {
        Lnk(Shortcut, doubt switch
        {
            "exeOutsideTheRoot" => @"C:\Tools\Zorbix.exe",
            "notAnExe" => App + @"\readme.txt",
            _ => Exe,
        });
        Action? after = null;
        switch (doubt)
        {
            case "otherShortcut":
                Lnk(Menu + @"\Other.lnk", @"C:\Tools\other.exe");
                break;
            case "otherShortcutUnknownTarget":
                _w.Fs.AddFile(Menu + @"\Other.lnk", ShortcutBytes.Build(null, appIds: Id));
                break;
            case "junction":
                _w.Fs.RemoveByAnotherProcess(Data);
                _w.Fs.AddDirectory(@"C:\Elsewhere").AddJunction(Data, @"C:\Elsewhere");
                break;
            case "foreignRootInside":
                Add("p", "Pixelvane", Data + @"\Pixelvane", null);
                _w.Fs.AddFile(Data + @"\Pixelvane\a.exe");
                break;
            case "programNamedAsTheId":
                Add("p", Id, @"C:\Program Files\Pixelvane", null);
                break;
            case "placeUnreadable":
                _w.Fs.AddDirectory(@"C:\Users\Public\Desktop\locked");
                after = () => _w.Fs.DenyAccess(@"C:\Users\Public\Desktop\locked");
                break;
        }

        var (_, _, result) = await SearchAsync(after);

        Assert.False(Proven(result));
    }

    [Theory]
    [InlineData("damaged")] // the ID cannot be understood: it may be ours
    [InlineData("linkShortcut")] // a cloud file is not read
    public async Task AShortcutWhichIsNotRead_NoProof(string kind)
    {
        Lnk(Shortcut, Exe);
        var other = Menu + @"\Other.lnk";
        if (kind == "damaged")
        {
            var bytes = ShortcutBytes.Build(@"C:\Tools\other.exe", appIds: Id);
            _w.Fs.AddFile(other, bytes[..^12]);
        }
        else
        {
            _w.Fs.AddSymbolicLink(other, @"C:\Cloud\other.lnk", isDirectory: false);
        }

        var (_, _, result) = await SearchAsync();

        Assert.False(Proven(result));
    }

    [Fact]
    public async Task ShortcutReadFailure_MarksTheFilesScanIncompleteWithoutProposingTheFolder()
    {
        Lnk(Shortcut, Exe);
        var other = Menu + @"\Other.lnk";
        Lnk(other, @"C:\Tools\other.exe", "app.other.viewer");

        var (_, _, result) = await SearchAsync(() =>
            _w.Fs.InjectFault(FakeFileSystemOperation.ReadAllBytes, other, IoErrorKind.AccessDenied, times: 2));

        Assert.False(Proven(result));
        Assert.Equal(ScanStatus.Incomplete, result.Status);
        Assert.Equal([FindingGroup.Files], result.UncheckedGroups);
    }

    [Fact] // S2-1: a root on a disk which is away is not an absent root - a copy of the program may be there
    public async Task RemoveAgain_TheVolumeOfTheRootIsAway_KeepsEverything()
    {
        const string root = @"E:\Zorbix";
        _w.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed);
        _w.Fs.AddDirectory(@"E:\").AddFile(root + @"\Zorbix.exe");
        _programs.RemoveAll(p => p.Id.Value == "z");
        Add("z", "Zorbix", root, root + @"\Zorbix.exe");
        Lnk(Shortcut, root + @"\Zorbix.exe");
        var (targets, index, result) = await SearchAsync(() => _w.Fs.RemoveByAnotherProcess(root));
        var operation = await RemoveAsync(targets, index, Found(result)!);
        await RestoreAsync(operation);
        _w.System.Environment.AddVolume(@"E:\", VolumeKind.Removable); // no longer a disk whose absence of a folder means anything

        var summary = await RemoveAgainAsync(operation);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Fact] // a shortcut which vanishes between the listing and the read does not hide the rest of its folder
    public void AVanishedShortcut_TheOthersAreStillRead()
    {
        Lnk(Menu + @"\A.lnk", Exe, "app.other.thing");
        Lnk(Shortcut, Exe);
        Lnk(Menu + @"\Zz.lnk", @"C:\Tools\other.exe");
        var files = Substitute.For<IFileSystem>();
        files.EnumerateDirectory(Arg.Any<string>()).Returns(c => _w.Fs.EnumerateDirectory(c.Arg<string>()));
        files.ReadAllBytes(Arg.Any<string>()).Returns(c => c.Arg<string>().EndsWith(@"\A.lnk", StringComparison.Ordinal)
            ? throw new SystemIoException(IoErrorKind.NotFound, c.Arg<string>(), "gone")
            : _w.Fs.ReadAllBytes(c.Arg<string>()));

        var (shortcuts, complete) = AppUserModelFolder.ReadShortcuts(_w.System.Environment, files, _normalizer, NullLogger.Instance);

        Assert.True(complete);
        Assert.Equal(2, shortcuts.Count(s => s.Id == Id));
    }

    [Fact] // S-10: only a word of a two-word name, and a related program is installed
    public async Task AFolderWhichMayBeShared_NoProof()
    {
        _programs.Clear();
        Add("z", "Zorbix Painter", App, Exe);
        Add("r", "Zorbix Studio", @"C:\Program Files\Studio", null);
        _w.Fs.AddDirectory(@"C:\Program Files\Studio");
        Lnk(Shortcut, Exe);

        var (_, _, result) = await SearchAsync();

        Assert.False(Proven(result));
    }

    [Fact] // the other target carried the same ID; its shortcut is gone already
    public async Task AnotherTargetHadTheSameId_NoProof()
    {
        const string second = @"C:\Program Files\Zorbix Viewer";
        Add("y", "Zorbix Viewer", second, second + @"\v.exe");
        _w.Fs.AddFile(second + @"\v.exe");
        Lnk(Shortcut, Exe);
        Lnk(Menu + @"\Viewer.lnk", second + @"\v.exe");

        var (_, _, result) = await SearchAsync(() => _w.Fs.RemoveByAnotherProcess(Menu + @"\Viewer.lnk"), ["y"]);

        Assert.False(Proven(result));
    }

    // ---- the re-checks are not weaker than the search (safety S1-1 ... S1-4): afterwards nothing of the folder moves ----

    private const string OtherExe = App + @"\pixelvane.exe";

    private void Successor(bool shortcut)
    {
        Add("p", "Pixelvane", App, OtherExe);
        _w.Fs.AddFile(OtherExe);
        if (shortcut)
        {
            Lnk(Menu + @"\Pixelvane.lnk", OtherExe);
        }
    }

    private async Task<Guid> RemovedAndRestoredAsync()
    {
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        var operation = await RemoveAsync(targets, index, Found(result)!);
        await RestoreAsync(operation);
        return operation;
    }

    [Theory]
    [InlineData("relatedElsewhere")] // S1-1a: conflicts with the folder itself
    [InlineData("successor")] // S1-1b: another program in the same install folder
    [InlineData("successorWithShortcut")]
    [InlineData("portableCopy")] // S1-2: the program is back without a record, with its exe and a shortcut
    [InlineData("portableCopyWithoutShortcut")]
    public async Task RemoveAgain_TheSystemChanged_KeepsEverything(string change)
    {
        var operation = await RemovedAndRestoredAsync();
        switch (change)
        {
            case "relatedElsewhere":
                Add("p", "Zorbix Studio", @"C:\Program Files\Studio", null);
                _w.Fs.AddDirectory(@"C:\Program Files\Studio");
                break;
            case "successor":
                Successor(shortcut: false);
                break;
            case "successorWithShortcut":
                Successor(shortcut: true);
                break;
            default:
                _w.Fs.AddFile(Exe, "new copy");
                if (change == "portableCopy")
                {
                    Lnk(Shortcut, Exe);
                }

                break;
        }

        var summary = await RemoveAgainAsync(operation);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Fact] // S1-2: what this very operation restored is not somebody else's copy
    public async Task RemoveAgain_TheExeAndTheShortcutRestoredByTheRecord_EverythingGoes()
    {
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync(uninstall: false);
        var operation = await RemoveAsync(targets, index, [.. result.Findings.Where(f => f.IsSelectedByDefault)]);
        Assert.False(Exists(Exe));
        Assert.False(Exists(Shortcut));
        await RestoreAsync(operation);
        Assert.True(Exists(Shortcut));

        var summary = await RemoveAgainAsync(operation);

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.Reason)));
        Assert.All(Contents, f => Assert.False(Exists(f)));
    }

    [Theory] // S1-3
    [InlineData("successor")]
    [InlineData("successorWithShortcut")]
    [InlineData("secondRoot")] // only the root of the shortcut's exe loses its trust, another stays Full
    public async Task Removal_TheRootOfTheShortcutsExeIsSharedNow_NothingIsRemoved(string change)
    {
        const string second = @"C:\Users\u\AppData\Local\Programs\Zorbix";
        var root = App;
        if (change == "secondRoot")
        {
            var contributor = Substitute.For<IAnchorContributor>();
            contributor.ContributeToTarget(Arg.Any<InstalledProgram>(), Arg.Any<CatalogSnapshot>())
                .Returns(new TargetContribution([], [App])); // a second fully trusted root, which stays
            _programs.RemoveAll(p => p.Id.Value == "z");
            Add("z", "Zorbix", second, second + @"\Zorbix.exe");
            contributor.ContributeForeignRoots(Arg.Any<CatalogSnapshot>()).Returns([]);
            _contributors.Add(contributor);
            _w.Fs.AddFile(second + @"\Zorbix.exe");
            root = second;
        }

        Lnk(Shortcut, root + @"\Zorbix.exe");
        var (targets, _, result) = await SearchAsync();
        var found = Found(result)!;
        Assert.Contains(found.Evidence, e => e.Kind == EvidenceKind.AppUserModelIdFolder);
        Add("p", "Pixelvane", root, root + @"\pixelvane.exe");
        _w.Fs.AddFile(root + @"\pixelvane.exe");
        if (change == "successorWithShortcut")
        {
            Lnk(Menu + @"\Pixelvane.lnk", root + @"\pixelvane.exe");
        }

        await RemoveAsync(targets, await Anchors.BuildIndexAsync(Snapshot(), targets, Ct), found);

        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Theory] // S1-4 (S-10): a related program appears after the search / after the restore
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARelatedProgramOfThePublisherAppearsLater_NothingIsRemoved(bool removeAgain)
    {
        _programs.RemoveAll(p => p.Id.Value == "z");
        Add("z", "Zorbix Painter", App, Exe, "Leppsoft");
        Lnk(Shortcut, Exe);
        var (targets, index, result) = await SearchAsync();
        var found = Found(result)!;
        Assert.Contains(found.Evidence, e => e.Kind == EvidenceKind.AppUserModelIdFolder);
        var operation = Guid.Empty;
        if (removeAgain)
        {
            operation = await RemoveAsync(targets, index, found);
            await RestoreAsync(operation);
        }

        Add("p", "Leppsoft Kit", @"C:\Program Files\Kit", null, "Leppsoft");
        _w.Fs.AddDirectory(@"C:\Program Files\Kit");
        if (removeAgain)
        {
            await RemoveAgainAsync(operation);
        }
        else
        {
            await RemoveAsync(targets, await Anchors.BuildIndexAsync(Snapshot(), targets, Ct), found);
        }

        Assert.All(Contents, f => Assert.True(Exists(f)));
    }

    [Fact] // another program inside the root of the target, with its own shortcut
    public async Task AForeignProgramInsideTheRoot_WithItsShortcut_NoProof()
    {
        const string inner = App + @"\plugins\Pixelvane";
        Add("p", "Pixelvane", inner, inner + @"\p.exe");
        _w.Fs.AddFile(inner + @"\p.exe");
        Lnk(Menu + @"\Pixelvane.lnk", inner + @"\p.exe");
        Lnk(Shortcut, Exe);

        var (_, _, result) = await SearchAsync();

        Assert.False(Proven(result));
    }

    [Fact] // R1-1: a desktop which cannot be reached looks like a missing one
    public async Task AMissingDesktop_NoProof()
    {
        Lnk(Shortcut, Exe);

        var (_, _, result) = await SearchAsync(() => _w.Fs.RemoveByAnotherProcess(@"C:\Users\Public\Desktop"));

        Assert.False(Proven(result));
    }

    [Theory]
    [InlineData("zorbix-viewer")] // no dots
    [InlineData("app.viewer.data")] // no word of the program
    public async Task AGenericId_ProvesNothing(string id)
    {
        _w.Fs.AddFile(Local + @"\" + id + @"\a.bin");
        Lnk(Shortcut, Exe, id);

        var (_, _, result) = await SearchAsync();

        Assert.False(Proven(result));
    }
}
