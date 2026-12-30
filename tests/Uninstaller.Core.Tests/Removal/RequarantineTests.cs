using Uninstaller.Testing;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-94 sections 1-3: restored objects go back to quarantine only while they are provably the same and nobody else's.</summary>
public sealed class RequarantineTests
{
    private const string Child = Folder + @"\a.txt";

    private RestoreFixture _f = new();
    private IAnchorService? _anchors; // null - a substitute: empty anchors, the index of _foreign
    private readonly List<IndexedProgram> _foreign = [];
    private readonly FakeServiceManager _services = new();
    private readonly FakeTaskScheduler _tasks = new();
    private readonly FakeFirewall _firewall = new();
    private CatalogSnapshot _catalog = new(1, [], ImmutableDictionary<string, SourceStatus>.Empty);

    private RequarantineExecutor Executor()
    {
        var anchors = Substitute.For<IAnchorService>();
        anchors.BuildForeignOnlyIndexAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<CancellationToken>()).Returns(_ =>
            new ForeignInstallIndex(new RemovalTargets(new ProgramId("search:any"), []), 1, [.. _foreign], PathTrie.Build(_foreign), []));
        anchors.CaptureTargetsAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Any<IReadOnlyList<ProgramId>>(),
            Arg.Any<CancellationToken>()).Returns(c => new RemovalTargets(c.ArgAt<ProgramId>(1), []));
        var used = _anchors ?? anchors;
        var catalog = Substitute.For<ICatalogRefresh>();
        catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => _catalog);
        return new(_f.Store, _services, _tasks, _firewall, _f.World.Journal, used, catalog,
            new PathNormalizer(_f.World.System.Environment, _f.Fs), NullLogger<RequarantineExecutor>.Instance);
    }

    private async Task<RequarantineSummary> Run(params RestoreId[] selection)
    {
        using var executor = Executor();
        return await executor.RunAsync(new(_f.Id, selection.Length == 0 ? null : selection), cancellationToken: Ct);
    }

    private async Task RestoreAll(FileConflictPolicy policy = FileConflictPolicy.Skip)
    {
        await _f.Restore(policy);
        _f.Session.End();
    }

    private async Task<QuarantineRecord[]> Records() => [.. await _f.Store.EnumerateAsync(Ct)];

    private async Task<QuarantineRecord> Old() => (await Records()).Single(r => r.OperationId == _f.Id);

    private static IndexedProgram Program(RestoreFixture f, string id, string root) => new(new ProgramId(id), "Other", null,
        [new PathNormalizer(f.World.System.Environment, f.Fs).Normalize(root, PathInputKind.Literal).Value!], [], [], [],
        NameProfile.Create("Other", null, []));

    [Fact]
    public async Task FilesAndRegistry_GoBackToQuarantine_AndCanBeRestoredAgain()
    {
        var file = _f.File();
        var key = _f.Reg();
        await RestoreAll();
        Assert.True(_f.Fs.Exists(Config));

        var summary = await Run();

        Assert.Null(summary.FailureCode);
        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Equal(2, summary.Items.Count);
        Assert.False(_f.Fs.Exists(Config));
        Assert.Null(_f.Registry.GetKeyInfo(Cu, View, Key));
        Assert.Equal(["RemovalStarted", "RemovalFinished"], _f.World.Journal.Entries.Select(e => e.Kind.ToString())
            .Where(k => k is "RemovalStarted" or "RemovalFinished"));
        var records = await Records();
        var old = records.Single(r => r.OperationId == _f.Id);
        Assert.Equal(2, old.CountByState[QuarantineItemState.Dismissed]);
        var fresh = records.Single(r => r.OperationId != _f.Id);
        Assert.Equal(2, fresh.CountByState[QuarantineItemState.InQuarantine]);
        Assert.Equal(_f.Session.Info.Program, fresh.Header!.Info.Program);
        Assert.Equal(QuarantineMode.Quarantine, fresh.Header.Info.Mode);

        using var restore = _f.Executor();
        var back = await restore.RestoreAsync(new(fresh.OperationId), cancellationToken: Ct);

        Assert.Equal(2, back.Counts[RestoreStatus.Restored]);
        Assert.True(_f.Fs.Exists(Config));
        Assert.True(file.Number > 0 && key.Number > 0);
    }

    // P-100 O-3: a program that declares the folder was installed meanwhile - the restored saves stay
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavesDeclaredByAnInstalledProgram_Stay(bool unreadable)
    {
        const string saves = @"C:\Users\u\AppData\LocalLow\Kelvor Works\Zorbix Quest";
        var folder = _f.File(saves, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\slot.sav", "s");
        await RestoreAll();
        _f.Fs.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nZorbix Quest");
        if (unreadable)
        {
            _f.Fs.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");
        }

        _foreign.Add(Program(_f, "demo", @"D:\Red Demo"));

        var summary = await Run();

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.True(_f.Fs.Exists(saves + @"\slot.sav"));
    }

    // BUG-049-02 (R3-2): what lies deep in a folder record is judged as an object of its own record - one shared word keeps it
    [Fact]
    public async Task OneSharedWordDeepInAFolderRecord_KeepsTheFolder()
    {
        _foreign.Add(new(new ProgramId("we"), "Wallpaper Engine", null, [], [], [], [],
            NameProfile.Create("Wallpaper Engine", null, [])));
        var folder = _f.File(Folder, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\deep\down\engine.dat", "s");
        await RestoreAll();

        var summary = await Run();

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.True(_f.Fs.Exists(Folder + @"\deep\down\engine.dat"));
    }

    // BUG-049-02 (R3-2): a saves folder declared inside a folder record, also when the declaration cannot be read
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavesDeclaredInsideAFolderRecord_KeepTheFolder(bool unreadable)
    {
        const string outer = @"C:\Users\u\AppData\LocalLow\Kelvor Works";
        var folder = _f.File(outer, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\Zorbix Quest\slot.sav", "s");
        await RestoreAll();
        _f.Fs.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nZorbix Quest");
        if (unreadable)
        {
            _f.Fs.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");
        }

        _foreign.Add(Program(_f, "demo", @"D:\Red Demo"));

        var summary = await Run();

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.True(_f.Fs.Exists(outer + @"\Zorbix Quest\slot.sav"));
    }

    // S-10 (BUG-049-02, S4-1): something appears in a restored folder at the very move - the folder goes back with it
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomethingAppearingDuringTheMoveOfAFolder_PutsItBack(bool empty)
    {
        var folder = _f.File(Folder, QuarantineItemKind.Directory);
        if (!empty)
        {
            _f.Fs.AddFile(folder.SlotPath! + @"\deep\keep.txt", "k");
        }

        await RestoreAll();
        var added = false;
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (!added && operation == FakeFileSystemOperation.Move && path.Equals(Folder, StringComparison.OrdinalIgnoreCase))
            {
                added = true;
                _f.Fs.AddFile(Folder + @"\late", "l");
            }
        };

        var summary = await Run();

        Assert.True(added);
        Assert.Equal((RemovalStatus.Failed, "ObjectChanged"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.True(_f.Fs.Exists(Folder + @"\late"));
        Assert.Equal(!empty, _f.Fs.Exists(Folder + @"\deep\keep.txt"));
    }

    [Fact]
    public async Task AFolderWhichCannotBePutBack_IsReportedAsChangedDuringTheMove()
    {
        _f.File(Folder, QuarantineItemKind.Directory);
        await RestoreAll();
        var moves = 0;
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation != FakeFileSystemOperation.Move || !(moves > 0 || path.Equals(Folder, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            if (++moves == 1)
            {
                _f.Fs.AddFile(Folder + @"\late", "l");
            }
            else if (moves == 2)
            {
                _f.Fs.AddDirectory(Folder); // the place is taken: nothing is replaced
            }
        };

        var summary = await Run();

        Assert.Equal((RemovalStatus.Failed, "ChangedDuringMove"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.False(_f.Fs.Exists(Folder + @"\late"));
        var fresh = (await Records()).Single(r => r.OperationId != _f.Id);
        Assert.Equal(1, fresh.CountByState[QuarantineItemState.InQuarantine]);
    }

    [Fact]
    public async Task SharedCounterWhichGrowsAfterTheContentsWereJudged_TheFolderStays()
    {
        _f = new(sharedFileRule: true);
        var folder = _f.File(Folder, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\a.dll", "d");
        await RestoreAll();
        var listed = 0;
        _f.Fs.OnOperation = (operation, path) =>
        {
            // The last listing before the move: the fingerprint, then the shared files.
            if (operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(Folder, StringComparison.OrdinalIgnoreCase))
            {
                listed++;
            }

            if (operation == FakeFileSystemOperation.GetQuarantineSourceIdentity && listed >= 3)
            {
                listed = int.MinValue;
                _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs",
                    Folder + @"\a.dll", RegistryValue.DWord(2));
            }
        };

        var summary = await Run();

        Assert.True(listed < 0);
        Assert.Equal(RemovalStatus.Failed, Assert.Single(summary.Items).Status);
        Assert.True(_f.Fs.Exists(Folder + @"\a.dll"));
    }

    // P-104: the restored settings key of a game which an installed program declares as its own stays
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsKeyDeclaredByAnInstalledProgram_Stays(bool unreadable)
    {
        const string settings = @"Software\Kelvor Works\Zorbix Quest";
        _f.Reg(settings);
        await RestoreAll();
        _f.Fs.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nZorbix Quest");
        if (unreadable)
        {
            _f.Fs.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");
        }

        _foreign.Add(Program(_f, "demo", @"D:\Red Demo"));

        var summary = await Run();

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.NotNull(_f.Registry.GetKeyInfo(Cu, View, settings));
    }

    // P-100: the proven saves folder of a company whose name shares a word with other programs is removed again
    [Fact]
    public async Task SavesUnderACompanyFolderSharingAWord_GoBackToQuarantine()
    {
        const string saves = @"C:\Users\u\AppData\LocalLow\SUPERHOT_Team\SUPERHOT";
        _foreign.Add(new(new ProgramId("we"), "Wallpaper Engine", null, [], [], [], [],
            NameProfile.Create("Wallpaper Engine", "Wallpaper Engine Team", [])));
        var folder = _f.File(saves, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\super.hot", "s");
        await RestoreAll();

        var summary = await Run();

        Assert.Equal((RemovalStatus.Quarantined, (string?)null), (Assert.Single(summary.Items).Status, summary.Items[0].Reason));
        Assert.False(_f.Fs.Exists(saves));
    }

    [Fact]
    public async Task FolderWithTheFileRestoredInside_BothGoBack()
    {
        _f.File(Child);
        var folder = _f.File(Folder, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\keep.txt", "k");
        await RestoreAll();

        var summary = await Run();

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.Reason)));
        Assert.False(_f.Fs.Exists(Folder));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("addInside")]
    [InlineData("editInside")]
    public async Task AnyChangeAfterTheRestore_KeepsTheObject(string change)
    {
        var inside = change.EndsWith("Inside", StringComparison.Ordinal);
        if (inside)
        {
            var folder = _f.File(Folder, QuarantineItemKind.Directory);
            _f.Fs.AddFile(folder.SlotPath! + @"\keep.txt", "k");
        }
        else
        {
            _f.File();
        }

        await RestoreAll();
        _f.World.Clock.Advance(TimeSpan.FromMinutes(1));
        switch (change)
        {
            case "edit":
                _f.Fs.AppendLine(Config, "more");
                break;
            case "replace":
                _f.Fs.DeleteFile(Config);
                _f.Fs.AddFile(Config, "old");
                break;
            case "addInside":
                _f.Fs.AddFile(Folder + @"\mine.txt", "mine");
                break;
            default:
                _f.Fs.AppendLine(Folder + @"\keep.txt", "more");
                break;
        }

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (item.Status, item.Reason));
        Assert.True(_f.Fs.Exists(inside ? Folder : Config));
        Assert.Equal(QuarantineItemState.Restored, (await Old()).Parts[0].Items[0].State);
    }

    [Fact]
    public async Task KeepBoth_OnlyTheRestoredCopyIsTaken()
    {
        _f.File();
        _f.Fs.AddFile(Config, "someone else's");
        await RestoreAll(FileConflictPolicy.KeepBoth);

        var summary = await Run();

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(summary.Items).Status);
        Assert.True(_f.Fs.Exists(Config));
        Assert.False(_f.Fs.Exists(App + @"\cfg (2).json"));
    }

    [Fact]
    public async Task RestoredByAnEarlierVersion_WithoutAFingerprint_IsKept()
    {
        var file = _f.File();
        _f.Fs.AddFile(Config, "old");
        _f.Fs.AppendLine(file.ManifestPath, _f.World.Outcome(file.Number, QuarantineOutcome.Restored));
        _f.Session.End();

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "NoRestoreProof"), (item.Status, item.Reason));
        Assert.True(_f.Fs.Exists(Config));
    }

    [Fact]
    public async Task InsideAnInstalledProgram_IsKept()
    {
        _f.File();
        _f.Reg();
        await RestoreAll();
        _foreign.Add(Program(_f, "reg:other", App));

        var summary = await Run();

        Assert.Equal(2, summary.Items.Count);
        Assert.Contains(summary.Items, i => i.Status == RemovalStatus.Quarantined); // the registry key lies elsewhere
        Assert.Equal("S-05", summary.Items.Single(i => i.Status == RemovalStatus.Skipped).Reason);
        Assert.True(_f.Fs.Exists(Config));
    }

    [Fact]
    public async Task ProgramListedUnderItsId_NothingIsTouched()
    {
        _f.File();
        await RestoreAll();
        var id = new ProgramId(_f.Session.Info.Program.ProgramId);
        _catalog = _catalog with
        {
            Programs = [new InstalledProgram(id, "Vendor App", "registry", new ProgramData { DisplayName = "Vendor App" }, [],
                ProgramTraits.None, InstallPathState.Present)],
        };

        var summary = await Run();

        Assert.Equal("ProgramStillListed", summary.FailureCode);
        Assert.True(_f.Fs.Exists(Config));
        Assert.Single(await Records());
    }

    [Fact]
    public async Task ChangedRegistryKey_IsKept()
    {
        _f.Reg();
        await RestoreAll();
        _f.Registry.SetValue(Cu, View, Key, "new", new RegistryStringValue("x"));

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (item.Status, item.Reason));
        Assert.NotNull(_f.Registry.GetKeyInfo(Cu, View, Key));
    }

    [Fact]
    public async Task QuarantineSwitchedOff_StillGoesToQuarantine()
    {
        _f.File();
        await RestoreAll();
        _f.World.Settings.Current.Returns(_f.World.Settings.Current with { UseFileQuarantine = false });

        await Run();

        var fresh = (await Records()).Single(r => r.OperationId != _f.Id);
        Assert.Equal(1, fresh.CountByState[QuarantineItemState.InQuarantine]);
    }

    private PathNormalizer Normalizer => new(_f.World.System.Environment, _f.Fs);

    private async Task RestoreSystemObjects()
    {
        var env = _f.World.System.Environment;
        using var restore = _f.Executor(handlers:
        [
            new ServiceRemovalHandler(_services, _f.Fs, env, Normalizer, NullLogger<ServiceRemovalHandler>.Instance),
            new TaskRemovalHandler(_tasks, _f.Fs, env, Normalizer, NullLogger<TaskRemovalHandler>.Instance),
            new FirewallRemovalHandler(_firewall, _f.Fs, env, Normalizer, NullLogger<FirewallRemovalHandler>.Instance),
        ]);
        var summary = await restore.RestoreAsync(new(_f.Id), cancellationToken: Ct);
        Assert.All(summary.Items, i => Assert.Equal((RestoreStatus.Restored, (string?)null), (i.Outcome.Status, i.Outcome.Reason)));
        _f.Session.End();
    }

    private async Task QuarantineSystemObjects()
    {
        const string Exe = App + @"\svc.exe";
        _f.Fs.AddFile(Exe, "x");
        _services.Add("ZorbixSvc", ServiceKind.OwnProcess, "\"" + Exe + "\"");
        _tasks.Add(@"\ZorbixTask", new ScheduledTaskAction(TaskActionKind.Exec, Exe));
        _firewall.Add("ZorbixRule", Exe);

        Assert.Equal(ServiceQuarantineStatus.Quarantined, (await _f.Session.QuarantineServiceChecked(_services, "ZorbixSvc", _ => null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(TaskQuarantineStatus.Quarantined, (await _f.Session.QuarantineTaskChecked(_tasks, @"\ZorbixTask", _ => null)).Status);
        Assert.Equal(FirewallQuarantineStatus.Quarantined,
            (await _f.Session.QuarantineFirewallRuleChecked(_firewall, "ZorbixRule", _ => null)).Status);
    }

    [Fact]
    public async Task ServiceTaskAndRule_GoBackToQuarantine()
    {
        await QuarantineSystemObjects();
        await RestoreSystemObjects();

        var summary = await Run();

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.Reason)));
        Assert.Equal(3, summary.Items.Count);
        Assert.Null(await _services.GetDetailsAsync("ZorbixSvc", Ct));
        Assert.Null(await _tasks.GetTaskDetailsAsync(@"\ZorbixTask", Ct));
        Assert.Equal(0, (await _firewall.GetRuleDetailsAsync("ZorbixRule", Ct)).Matches);
    }

    [Fact]
    public async Task ServiceTaskAndRule_OfAnInstalledProgram_AreKept()
    {
        await QuarantineSystemObjects();
        await RestoreSystemObjects();
        _foreign.Add(Program(_f, "reg:other", App));

        var summary = await Run();

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.NotNull(await _services.GetDetailsAsync("ZorbixSvc", Ct));
    }

    [Fact]
    public async Task OnlyTheSelectionIsTaken_AndRemovingFromTheListKeepsTheUpperItems()
    {
        var first = _f.File();
        var second = _f.File(App + @"\other.json");
        await _f.Restore(selection: new RestoreId(first.ManifestPath, first.Number));
        _f.Session.End();

        Assert.True(await _f.Store.DismissRestoredAsync(_f.Id, Ct));

        var items = (await Old()).Parts.SelectMany(p => p.Items).ToDictionary(i => i.Number);
        Assert.Equal(QuarantineItemState.Dismissed, items[first.Number].State);
        Assert.Equal(QuarantineItemState.InQuarantine, items[second.Number].State);
        Assert.True(_f.Fs.Exists(second.SlotPath!));
        Assert.True(_f.Fs.Exists(Config));
    }

    // ---- the program is here again (S1-1, S1-2, R1-1): the real anchor service ----

    private const string Root = @"C:\Users\u\AppData\Local\Programs\Vendor App";
    private const string RoamingData = @"C:\Users\u\AppData\Roaming\Vendor App\cfg.json";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\VendorApp";

    private void UseRealAnchors(ProgramData data)
    {
        var settings = _f.World.Settings;
        _anchors = new AnchorService(Normalizer, _f.World.System.Environment, _f.Fs, _f.Registry, new FakePackageManager(), settings, [],
            new ListLogger<AnchorService>());
        List(_f.Session.Info.Program.ProgramId, data, @"HKCU\" + UninstallKey);
    }

    private void List(string id, ProgramData data, params string[] keys) => _catalog = _catalog with
    {
        Programs = [.. _catalog.Programs, new InstalledProgram(new ProgramId(id), data.DisplayName!, "registry", data, [.. keys],
            ProgramTraits.None, InstallPathState.Present)],
    };

    private static ProgramData Installed(string? location = Root, string? uninstall = null) => new()
    {
        DisplayName = "Vendor App",
        Publisher = "Vendor",
        InstallLocation = location is null ? null : new RegText(location, false),
        UninstallString = uninstall is null ? null : new RegText(uninstall, false),
    };

    private void UninstallEntry() => _f.Reg(UninstallKey, keys: [new("", [Value with { Name = "DisplayName" }])]);

    private void ProgramFolder()
    {
        var folder = _f.File(Root, QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\app.exe", "exe");
    }

    // Listed under its own id and not provably a leftover (R2-1); "installed again" is for the one found under another id.
    private Task AssertStillListed(params string[] stays) => AssertRefused("ProgramStillListed", stays);

    private Task AssertInstalledAgain(params string[] stays) => AssertRefused("ProgramInstalledAgain", stays);

    private async Task AssertRefused(string code, string[] stays)
    {
        var summary = await Run();

        Assert.Equal(code, summary.FailureCode);
        Assert.Empty(summary.Items);
        Assert.All(stays, path => Assert.True(_f.Fs.Exists(path)));
        Assert.Single(await Records());
    }

    private async Task AssertAllQuarantined()
    {
        var summary = await Run();

        Assert.Null(summary.FailureCode);
        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.Reason)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"C:\\ProgramData\\Package Cache\\{1d2e3f00-0000-0000-0000-000000000001}\\setup.exe\" /uninstall")]
    public async Task SameProgramListed_WithoutAKnownFolder_IsRefused(string? uninstall)
    {
        UninstallEntry();
        _f.File(RoamingData);
        await RestoreAll();
        _f.Fs.AddFile(@"C:\ProgramData\Package Cache\{1d2e3f00-0000-0000-0000-000000000001}\setup.exe", "s");
        UseRealAnchors(Installed(location: null, uninstall));

        await AssertStillListed(RoamingData);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnLeftover_TheRestoredFolder_WithOrWithoutAFileRestoredInside_GoesBack(bool fileOfItsOwn)
    {
        UninstallEntry();
        if (fileOfItsOwn)
        {
            _f.File(Root + @"\own.dat");
        }

        ProgramFolder();
        await RestoreAll();
        UseRealAnchors(Installed());

        await AssertAllQuarantined();
        Assert.False(_f.Fs.Exists(Root));
    }

    [Fact]
    public async Task OwnLeftover_AFolderRemovedElementByElement_GoesBack()
    {
        UninstallEntry();
        _f.File(Root + @"\a.dat");
        _f.File(Root + @"\sub\b.dat");
        await RestoreAll();
        UseRealAnchors(Installed());

        await AssertAllQuarantined();
        Assert.False(_f.Fs.Exists(Root + @"\a.dat"));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("emptyFolder")]
    [InlineData("edited")]
    public async Task AnythingElseInTheProgramFolder_IsRefused(string extra)
    {
        UninstallEntry();
        _f.File(Root + @"\a.dat");
        await RestoreAll();
        _f.World.Clock.Advance(TimeSpan.FromMinutes(1));
        switch (extra)
        {
            case "file":
                _f.Fs.AddFile(Root + @"\new.exe", "n");
                break;
            case "emptyFolder":
                _f.Fs.AddDirectory(Root + @"\new");
                break;
            default:
                _f.Fs.AppendLine(Root + @"\a.dat", "more");
                break;
        }

        UseRealAnchors(Installed());

        await AssertStillListed(Root + @"\a.dat");
    }

    [Fact]
    public async Task TheRestoredProgramFolderThatChanged_IsRefused_EvenIfWhatIsLeftWasRestored()
    {
        UninstallEntry();
        _f.File(Root + @"\own.dat");
        ProgramFolder();
        await RestoreAll();
        _f.Fs.DeleteFile(Root + @"\app.exe");
        UseRealAnchors(Installed());

        await AssertStillListed(Root + @"\own.dat");
    }

    [Fact]
    public async Task AProgramFolderNotRestoredByThisOperation_IsRefused()
    {
        UninstallEntry();
        _f.File(RoamingData);
        await RestoreAll();
        _f.Fs.AddFile(Root + @"\app.exe", "new install");
        UseRealAnchors(Installed());

        await AssertStillListed(RoamingData);
    }

    [Theory]
    [InlineData("Vendor App", "Vendor")]
    [InlineData("Vendor App 2.1 (x64)", "Vendor")]
    [InlineData("App", "Vendor")]
    public async Task ReinstalledUnderAnotherId_TheFilesAndKeysInThePublisherFolderStay(string name, string publisher)
    {
        const string Data = @"C:\Users\u\AppData\Roaming\Vendor\cfg.json";
        _f.File(Data);
        _f.Reg(@"Software\Vendor\Settings");
        await RestoreAll();
        List("reg:other-id", new ProgramData { DisplayName = name, Publisher = publisher });

        await AssertInstalledAgain(Data);
        Assert.NotNull(_f.Registry.GetKeyInfo(Cu, View, @"Software\Vendor\Settings"));
    }

    // ---- another program of the same publisher (S2-1) ----

    private void Neighbour(string name, string publisher)
    {
        _anchors = new AnchorService(Normalizer, _f.World.System.Environment, _f.Fs, _f.Registry, new FakePackageManager(), _f.World.Settings,
            [], new ListLogger<AnchorService>());
        List("reg:neighbour", new ProgramData { DisplayName = name, Publisher = publisher });
    }

    [Theory]
    [InlineData("Vendor")]
    [InlineData("Microsoft")]
    public async Task ThePublisherFolderOrKeyAbove_KeepsItsPartsAsItKeepsTheWhole(string publisher)
    {
        var file = @"C:\Users\u\AppData\Roaming\" + publisher + @"\cfg.json";
        var key = @"Software\" + publisher;
        _f.File(file);
        _f.Reg(key, "shared");
        _f.Reg(key + @"\Settings");
        await RestoreAll();
        Neighbour("Quxmatic", publisher);

        var summary = await Run();

        Assert.Equal(3, summary.Items.Count);
        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Skipped, "S-06"), (i.Status, i.Reason)));
        Assert.True(_f.Fs.Exists(file));
        Assert.NotNull(_f.Registry.GetValue(Cu, View, key, "shared"));
        Assert.NotNull(_f.Registry.GetKeyInfo(Cu, View, key + @"\Settings"));
    }

    [Fact]
    public async Task TheProgramsOwnFolderInsideThePublisherFolder_GoesBack()
    {
        const string Own = @"C:\Users\u\AppData\Roaming\Vendor\Vendor App\cfg.json";
        _f.File(Own);
        _f.Reg(@"Software\Vendor\Vendor App\Settings");
        await RestoreAll();
        Neighbour("Quxmatic", "Vendor");

        await AssertAllQuarantined();

        Assert.False(_f.Fs.Exists(Own));
    }

    // ---- a Windows list whose value name is the program's exe (P-95) ----

    private const string MuiCache = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    private const string MuiExe = @"C:\Users\u\AppData\Local\Programs\Zorbix\zorbix.exe";
    private const string MuiValue = MuiExe + ".FriendlyAppName";

    private void MicrosoftNeighbour(string[]? roots = null, string[]? exes = null)
    {
        ImmutableArray<NormalizedPath> Paths(string[]? raw) => [.. (raw ?? []).Select(p => Normalizer.Normalize(p, PathInputKind.Literal).Value!)];
        _foreign.Add(new IndexedProgram(new ProgramId("reg:ms"), "Quxmatic", null, Paths(roots), Paths(exes), [], [],
            NameProfile.Create("Quxmatic", "Microsoft", [])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the exe came back from this record unchanged: it is the program's own
    public async Task AMuiCacheValueOfTheProgramsExe_GoesBack_DespiteMicrosoftInItsPath(bool exeRestored)
    {
        _f.Reg(MuiCache, MuiValue);
        if (exeRestored)
        {
            _f.File(MuiExe);
        }

        await RestoreAll();
        MicrosoftNeighbour();

        await AssertAllQuarantined();

        Assert.Null(_f.Registry.GetValueBytes(Cu, View, MuiCache, MuiValue));
    }

    [Fact]
    public async Task ASharedDllsCounterOfTheProgramsExe_GoesBack_DespiteMicrosoftInItsPath()
    {
        const string Counters = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
        const RegistryHive Lm = RegistryHive.LocalMachine;
        var bytes = RegFileWriter.Write(new(Lm, Counters,
            [new("", [new RegistrySnapshotValue(MuiExe, new RegistryValueBytes(4, [1, 0, 0, 0]))])]));
        var handle = _f.Session.Plan(new(QuarantineItemKind.RegistryValue, @"HKLM\" + Counters, QuarantineSlotKind.Registry, bytes.Length)
        {
            Data = RegistryItemData.Encode(_f.World.Key(@"HKLM\" + Counters), _f.World.System.Environment.CurrentUserSid),
            ValueName = MuiExe,
        }).Item!;
        _f.Fs.AddFile(handle.SlotPath!, bytes);
        Assert.Null(_f.Session.Complete(handle, QuarantineOutcome.Moved));
        await RestoreAll();
        MicrosoftNeighbour();

        await AssertAllQuarantined();

        Assert.Null(_f.Registry.GetValueBytes(Lm, View, Counters, MuiExe));
    }

    [Fact]
    public async Task ACompatibilityAssistantEntryOfTheProgramsExe_GoesBack_DespiteMicrosoftInItsPath()
    {
        const string store = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
        _f.Reg(store, MuiExe);
        await RestoreAll();
        MicrosoftNeighbour();

        await AssertAllQuarantined();

        Assert.Null(_f.Registry.GetValueBytes(Cu, View, store, MuiExe));
    }

    [Theory]
    [InlineData("missing", RemovalStatus.Quarantined)]
    [InlineData("restoredExe", RemovalStatus.Skipped)]
    [InlineData("unreadable", RemovalStatus.Skipped)]
    [InlineData("afterBackup", RemovalStatus.Skipped)]
    [InlineData("foreignExe", RemovalStatus.Skipped)]
    public async Task Layers_CanBeQuarantinedAgainOnlyIfTheExeIsAbsent(string state, RemovalStatus expected)
    {
        const string layers = SharedRegistryLocations.CompatibilityLayersContainer;
        var (type, data) = RegistryValueCodec.Encode(RegistryValue.String("~ WIN7RTM"));
        var value = _f.Reg(layers, MuiExe, [new("", [new(MuiExe, new RegistryValueBytes(type, [.. data]))])]);
        if (state == "restoredExe")
        {
            _f.File(MuiExe);
        }

        await RestoreAll();
        if (state == "unreadable")
        {
            _f.Fs.InjectFault(FakeFileSystemOperation.GetQuarantineSource, MuiExe, IoErrorKind.AccessDenied, times: 20);
        }
        if (state == "afterBackup")
        {
            _f.Fs.OnOperation = (operation, path) =>
            {
                if (operation == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".reg", StringComparison.OrdinalIgnoreCase))
                {
                    _f.Fs.AddFile(MuiExe);
                }
            };
        }
        if (state == "foreignExe")
        {
            MicrosoftNeighbour(exes: [MuiExe]);
        }

        var item = Assert.Single((await Run(new RestoreId(value.ManifestPath, value.Number))).Items);

        Assert.Equal(expected, item.Status);
        Assert.Equal(expected == RemovalStatus.Skipped, _f.Registry.GetValue(Cu, View, layers, MuiExe) is not null);
    }

    [Fact]
    public async Task AMuiCacheValue_OfAnExeInsideTheRestoredProgramFolder_GoesBack()
    {
        _f.Reg(MuiCache, MuiValue);
        _f.File(MuiExe[..MuiExe.LastIndexOf('\\')] + @"\own.dat");
        var folder = _f.File(MuiExe[..MuiExe.LastIndexOf('\\')], QuarantineItemKind.Directory);
        _f.Fs.AddFile(folder.SlotPath! + @"\zorbix.exe", "exe");
        await RestoreAll();
        MicrosoftNeighbour();

        await AssertAllQuarantined();
    }

    [Theory]
    [InlineData("newExe", "S-06")]
    [InlineData("changedExe", "S-06")]
    [InlineData("foreignRoot", "S-05")]
    [InlineData("foreignExe", "S-06")]
    public async Task AMuiCacheValue_WhoseExeIsNoLongerTheProgramsOwn_IsKept(string what, string reason)
    {
        var value = _f.Reg(MuiCache, MuiValue);
        if (what == "changedExe")
        {
            _f.File(MuiExe);
        }

        await RestoreAll();
        if (what == "newExe")
        {
            _f.Fs.AddFile(MuiExe, "another program");
        }
        else if (what == "changedExe")
        {
            _f.World.Clock.Advance(TimeSpan.FromMinutes(1));
            _f.Fs.AppendLine(MuiExe, "more");
        }

        MicrosoftNeighbour(what == "foreignRoot" ? [MuiExe[..MuiExe.LastIndexOf('\\')]] : null, what == "foreignExe" ? [MuiExe] : null);

        var item = Assert.Single((await Run(new RestoreId(value.ManifestPath, value.Number))).Items);

        Assert.Equal((RemovalStatus.Skipped, reason), (item.Status, item.Reason));
        Assert.NotNull(_f.Registry.GetValueBytes(Cu, View, MuiCache, MuiValue));
    }

    // ---- S-06, S-09, links, pairs ----

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Roaming\Zorbix")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Zorbix\data\x.json")]
    public async Task TheNameOfAnInstalledProgram_OnTheObjectOrAbove_KeepsIt(string path)
    {
        var folder = path.EndsWith("Zorbix", StringComparison.Ordinal);
        _f.File(path, folder ? QuarantineItemKind.Directory : QuarantineItemKind.File);
        await RestoreAll();
        _foreign.Add(new IndexedProgram(new ProgramId("reg:zorbix"), "Zorbix", null, [], [], [], [], NameProfile.Create("Zorbix", null, [])));

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (item.Status, item.Reason));
        Assert.True(_f.Fs.Exists(path));
    }

    [Fact]
    public async Task AFileThatBecameASharedDll_IsKept()
    {
        _f = new RestoreFixture(sharedFileRule: true);
        _f.File();
        await RestoreAll();
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", Config,
            new RegistryDWordValue(2));

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "S-09"), (item.Status, item.Reason));
        Assert.True(_f.Fs.Exists(Config));
    }

    [Fact]
    public async Task ALink_GoesBackAsALink_ItsTargetStays()
    {
        const string Link = App + @"\link";
        _f.File(Link, QuarantineItemKind.Link);
        await RestoreAll();
        _f.Fs.AddFile(@"C:\Windows\keep.dll", "w");

        await AssertAllQuarantined();

        Assert.False(_f.Fs.Exists(Link));
        Assert.True(_f.Fs.Exists(@"C:\Windows\keep.dll"));
    }

    [Fact]
    public async Task AFolderReplacedByALink_IsKept()
    {
        _f.File(Folder, QuarantineItemKind.Directory);
        await RestoreAll();
        _f.Fs.DeleteEmptyDirectory(Folder);
        _f.Fs.AddFile(@"C:\Data\precious.txt", "p").AddJunction(Folder, @"C:\Data");

        var item = Assert.Single((await Run()).Items);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (item.Status, item.Reason));
        Assert.True(_f.Fs.Exists(Folder));
        Assert.True(_f.Fs.Exists(@"C:\Data\precious.txt"));
    }

    [Fact]
    public async Task AStartupEntryAndItsMark_GoBackTogether_TheMarkAloneStays()
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        var source = _f.Reg(RunKey, "Zorbix");
        var mark = _f.Reg(Approved, "Zorbix");
        await RestoreAll();

        var alone = Assert.Single((await Run(new RestoreId(mark.ManifestPath, mark.Number))).Items);

        Assert.Equal((RemovalStatus.Skipped, "SourceKept"), (alone.Status, alone.Reason));
        await AssertAllQuarantined();
        Assert.Null(_f.Registry.GetValue(Cu, View, RunKey, "Zorbix"));
        Assert.Null(_f.Registry.GetValue(Cu, View, Approved, "Zorbix"));
        Assert.True(source.Number < mark.Number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAssociationReset_GoesBack_OnlyWhileItsHandlerIsTheOriginalOne(bool unchanged)
    {
        const string Extension = @"Software\Classes\.zbx";
        const string Command = @"Software\Classes\Zorbix.Doc\shell\open\command";
        const string Exe = App + @"\zorbix.exe";
        _f.Fs.AddFile(Exe, "x");
        _f.Registry.AddValue(Cu, View, Command, string.Empty, RegistryValue.String($"\"{Exe}\" \"%1\""));
        var key = _f.World.Key(@"HKCU\" + Extension);
        var bytes = RegFileWriter.Write(new(Cu, Extension, [new("", [new RegistrySnapshotValue(string.Empty,
            new RegistryValueBytes(1, [.. System.Text.Encoding.Unicode.GetBytes("Zorbix.Doc\0")]))])]));
        var data = new Dictionary<string, string>(RegistryItemData.Encode(key, _f.World.System.Environment.CurrentUserSid))
        {
            [AssociationLocations.OwnerExeKey] = Exe,
        };
        var handle = _f.Session.Plan(new(QuarantineItemKind.RegistryValue, @"HKCU\" + Extension, QuarantineSlotKind.Registry, bytes.Length)
        {
            Data = data,
            ValueName = string.Empty,
        }).Item!;
        _f.Fs.AddFile(handle.SlotPath!, bytes);
        Assert.Null(_f.Session.Complete(handle, QuarantineOutcome.Moved));
        await RestoreAll();
        if (!unchanged)
        {
            _f.Registry.SetValue(Cu, View, Command, string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
        }

        var item = Assert.Single((await Run()).Items);

        Assert.Equal(unchanged ? (RemovalStatus.Quarantined, (string?)null) : (RemovalStatus.Skipped, "ProgIdChanged"), (item.Status, item.Reason));
        Assert.Equal(unchanged, _f.Registry.GetValueBytes(Cu, View, Extension, string.Empty) is null);
    }

    [Theory]
    [InlineData("service")]
    [InlineData("task")]
    [InlineData("rule")]
    public async Task AServiceTaskOrRuleChangedAfterTheRestore_IsKept(string changed)
    {
        await QuarantineSystemObjects();
        await RestoreSystemObjects();
        const string Other = App + @"\other.exe";
        _f.Fs.AddFile(Other, "x");
        switch (changed)
        {
            case "service":
                _services.Add("ZorbixSvc", ServiceKind.OwnProcess, "\"" + Other + "\"");
                break;
            case "task":
                _tasks.Remove(@"\ZorbixTask").Add(@"\ZorbixTask", new ScheduledTaskAction(TaskActionKind.Exec, Other));
                break;
            default:
                _firewall.ChangeData("ZorbixRule", rule => rule with { ApplicationName = Other });
                break;
        }

        var summary = await Run();

        Assert.Equal("ObjectChanged", Assert.Single(summary.Items, i => i.Status == RemovalStatus.Skipped).Reason);
        Assert.Equal(2, summary.Items.Count(i => i.Status == RemovalStatus.Quarantined));
    }

    // ---- the manifest, "remove from the list", stops ----

    [Fact]
    public async Task TheFingerprintIsWrittenAndRead_AndDismissedCountsOnlyAfterRestored()
    {
        var file = _f.File();
        var held = _f.File(App + @"\held.json");
        await _f.Restore(selection: new RestoreId(file.ManifestPath, file.Number));
        _f.Session.End();
        _f.Fs.AppendLine(file.ManifestPath, _f.World.Outcome(held.Number, QuarantineOutcome.Dismissed));

        var items = (await Old()).Parts.SelectMany(p => p.Items).ToDictionary(i => i.Number);

        Assert.StartsWith("F|", items[file.Number].RestoreProof, StringComparison.Ordinal);
        Assert.Equal(QuarantineItemState.InQuarantine, items[held.Number].State);
        Assert.Null(items[held.Number].RestoreProof);
    }

    [Fact]
    public async Task RemoveFromTheList_LeavesTheCopyOfWhatIsStillHeld()
    {
        var restored = _f.Reg();
        var held = _f.Reg(@"Software\Acme\Other");
        await _f.Restore(selection: new RestoreId(restored.ManifestPath, restored.Number));
        _f.Session.End();

        Assert.True(await _f.Store.DismissRestoredAsync(_f.Id, Ct));

        Assert.True(_f.Fs.Exists(held.SlotPath!));
        Assert.True(_f.Fs.Exists(restored.SlotPath!)); // the folder stays, and with it every copy
    }

    private sealed class Now(Action<RestoreProgress> action) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value) => action(value);
    }

    [Fact]
    public async Task Stop_BetweenItems_TheRestStays()
    {
        _f.File();
        _f.File(App + @"\other.json");
        await RestoreAll();
        using var stop = new CancellationTokenSource();
        using var executor = Executor();

        var summary = await executor.RunAsync(new(_f.Id), new Now(_ => stop.Cancel()), stop.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal([RemovalStatus.Quarantined, RemovalStatus.NotExecuted], summary.Items.Select(i => i.Status));
        Assert.True(_f.Fs.Exists(App + @"\other.json"));
    }

    [Theory]
    [InlineData(JournalActionKind.RemovalStarted, 0)]
    [InlineData(JournalActionKind.RemovalPlanned, 0)]
    [InlineData(JournalActionKind.RemovalItemResult, 1)]
    public async Task WithoutTheJournal_NothingMoreIsMoved(JournalActionKind failing, int moved)
    {
        _f.File();
        _f.File(App + @"\other.json");
        await RestoreAll();
        _f.World.Journal.FailOn = failing;

        var summary = await Run();

        Assert.Equal("JournalUnavailable", summary.FailureCode);
        Assert.Equal(moved, summary.Items.Count(i => i.Status == RemovalStatus.Quarantined));
        Assert.Equal(2 - moved, new[] { Config, App + @"\other.json" }.Count(_f.Fs.Exists));
    }

    [Fact]
    public async Task TheOldRecordCannotBeUpdatedAfterTheMove_TheObjectIsInQuarantine_AndASecondRunFindsNothing()
    {
        var file = _f.File();
        await RestoreAll();
        _f.Fs.InjectFault(FakeFileSystemOperation.AppendLine, file.ManifestPath, IoErrorKind.AccessDenied);

        await AssertAllQuarantined();

        Assert.Equal(QuarantineItemState.Restored, (await Old()).Parts[0].Items[0].State);
        Assert.Equal(1, (await Records()).Single(r => r.OperationId != _f.Id).CountByState[QuarantineItemState.InQuarantine]);
        Assert.Equal(RemovalStatus.AlreadyAbsent, Assert.Single((await Run()).Items).Status);
    }
}
