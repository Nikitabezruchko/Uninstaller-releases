using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-049-03: a ticked folder strictly inside %TEMP% goes to quarantine as one move, at any confidence, unless something
/// of another program, a foreign or skipped finding, saves or a protected place is inside (narrow exception of S-10/S-06/S-14).</summary>
public sealed class TempFolderTests
{
    private const string Temp = @"C:\Users\u\AppData\Local\Temp";
    private const string Folder = Temp + @"\discord-cache";

    private readonly RemovalFixture _f = new();
    private readonly List<string> _moves = [];
    private readonly RecheckCounter _rechecks = new();
    private List<IndexedProgram> _foreign = [];

    public TempFolderTests()
    {
        // "node.exe" below is this program's by name: element-wise it stays (S-06).
        _foreign = [Program("Node.js")];
    }

    private IndexedProgram Program(string name, string? root = null, string? exe = null) => new(new ProgramId(name), name, null,
        root is null ? [] : [Path(root)], exe is null ? [] : [Path(exe)], [], [], NameProfile.Create(name, null, []));

    private NormalizedPath Path(string path) => _f.Normalizer.Normalize(path, PathInputKind.Literal).Value!;

    private ForeignInstallIndex Index() => new(_f.Targets, 1, _foreign, PathTrie.Build(_foreign), []);

    private ISafetyGuard Guard() => new SafetyGuard(_f.Normalizer, _f.World.System.Environment, _f.Fs, _f.Registry, _f.World.Settings,
        [new ForeignRootRule(), new SharedFileRule(_f.Registry, _f.Normalizer, new ListLogger<SharedFileRule>()), _rechecks], _f.World.GuardLog);

    private sealed class RecheckCounter : ISafetyRule
    {
        public int Count { get; private set; }

        public SafetyRuleId Id => SafetyRuleId.S05;

        public SafetyVerdict? Check(SafetyCheck check)
        {
            Count += check.IsRecheck ? 1 : 0;
            return null;
        }
    }

    private void Add(string folder, params string[] relative)
    {
        foreach (var path in relative)
        {
            _f.Fs.AddFile(folder + @"\" + path, "abc");
        }
    }

    private Finding Low(string path, FindingGroup group = FindingGroup.Files, RemovalTarget? owner = null, bool folder = true,
        bool covers = true, Confidence confidence = Confidence.Low)
    {
        owner ??= _f.Targets.Primary;
        var evidence = new Evidence(confidence == Confidence.Low ? EvidenceKind.NameToken : EvidenceKind.ExactProgramName, confidence, owner.Program, Temp,
            [new(EvidenceDataKeys.Tokens, "discord")], coversContents: covers);
        return Finding.Create(new Candidate(new FileSystemTarget(Path(path), folder), group, [evidence]), owner, _f.Targets);
    }

    private async Task<Finding> Scan(Finding finding, params Finding[] others)
    {
        var consolidator = new FolderConsolidator(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer,
            new RegistryValuePathReader(_f.Normalizer), new ListLogger<FolderConsolidator>());
        var index = Index();
        var input = new ConsolidationInput(Guard(), new SafetyContext { Index = index }, index, new OwnershipResolver(index, []),
            new HashSet<FindingTarget>(), 1);
        return (await consolidator.ConsolidateAsync([finding, .. others], input, Ct))[0];
    }

    private async Task<RemovalSummary> Run(Finding finding, Action<FakeFileSystemOperation, string>? on = null, CancellationToken? token = null)
    {
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                _moves.Add(path);
            }

            on?.Invoke(operation, path);
        };
        return await _f.Executor(Guard()).ExecuteAsync(new(_f.Targets, [finding]), Index(), cancellationToken: token ?? Ct);
    }

    [Fact]
    public async Task LowFolderInTemp_IsPlannedWhole_AndGoesAsOneMove_WithNameNeighbours()
    {
        Add(Folder, "a", @"sub\node.exe", @"sub\deep\c");

        var finding = await Scan(Low(Folder));

        Assert.Equal(ContentMode.Whole, finding.Contents!.Mode);
        Assert.True(finding.Contents.TakesEverything); // the screen says so (R6-2)
        Assert.False(finding.IsSelectedByDefault);
        Assert.Empty(finding.Contents.Excluded);
        Assert.Equal(9, finding.SizeBytes);
        var item = Assert.Single((await Run(finding)).Items);
        Assert.Equal((RemovalStatus.Quarantined, 9L), (item.Status, item.MovedBytes));
        Assert.Equal([Folder], _moves);
        Assert.False(_f.Fs.Exists(Folder));
    }

    [Fact]
    public async Task TheMove_DoesNotRecheckEveryElement()
    {
        Add(Folder, [.. Enumerable.Range(0, 200).Select(n => $@"sub{n % 4}\f{n}")]);
        var finding = await Scan(Low(Folder));

        await Run(finding);

        Assert.Equal(1, _rechecks.Count);
        Assert.Equal([Folder], _moves);
    }

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Roaming\discord-cache")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp2\discord-cache")]
    public async Task OutsideTemp_NothingChanges(string folder)
    {
        Add(folder, "a", "node.exe");

        var finding = await Scan(Low(folder));

        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
        Assert.False(finding.Contents.TakesEverything);
        await Run(finding);
        Assert.True(_f.Fs.Exists(folder + @"\node.exe"));
        Assert.False(_f.Fs.Exists(folder + @"\a"));
    }

    // S6-1: the user agreed for folders he ticked himself, not for what the application ticked.
    [Fact]
    public async Task FolderTickedByDefault_IsRemovedAsBefore_AndTheNeighboursFileStays()
    {
        Add(Folder, "a", "Node.js"); // the exact name of another program: stays in any folder but a ticked one of %TEMP%

        var finding = await Scan(Low(Folder, confidence: Confidence.Medium));

        Assert.True(finding.IsSelectedByDefault);
        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
        await Run(finding);
        Assert.True(_f.Fs.Exists(Folder + @"\Node.js"));
        Assert.False(_f.Fs.Exists(Folder + @"\a"));
    }

    // S-11: a folder which is itself game saves keeps the old, careful path, ticked by the user or not.
    [Fact]
    public async Task FolderWhichIsItselfSaves_NoException()
    {
        Add(Folder, "a", "Node.js");

        var finding = await Scan(Low(Folder, FindingGroup.Saves));

        Assert.False(finding.IsSelectedByDefault);
        Assert.False(finding.Contents!.TakesEverything);
        Assert.Equal(ContentMode.ElementWise, finding.Contents.Mode);
    }

    // S6-2: %TEMP% which holds (or is) a protected folder, or lies in another profile, is not believed.
    [Theory]
    [InlineData(@"C:\Users\Temp", null, @"C:\Users\Temp\AppData\Roaming\discord-cache")]
    [InlineData(@"C:\Users\Temp", KnownFolder.UserProfile, @"C:\Users\Temp\AppData\Roaming\discord-cache")]
    [InlineData(@"C:\Users\other\AppData\Local\Temp", null, @"C:\Users\other\AppData\Local\Temp\discord-cache")]
    [InlineData(@"D:\Users\other\AppData\Local\Temp", null, @"D:\Users\other\AppData\Local\Temp\discord-cache")]
    [InlineData(@"C:\Stuff\Temp", KnownFolder.Documents, @"C:\Stuff\Temp\discord-cache")]
    [InlineData(@"C:\Stuff\Temp", KnownFolder.RoamingAppData, @"C:\Stuff\Temp\discord-cache")]
    public async Task TempWhichIsNotOnlyTemporary_NoException(string temp, KnownFolder? alsoInside, string folder)
    {
        var environment = _f.World.System.Environment;
        environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        environment.SetKnownFolder(KnownFolder.UserTemp, temp);
        if (alsoInside is { } known)
        {
            environment.SetKnownFolder(known, known == KnownFolder.UserProfile ? temp : temp + @"\moved");
        }

        Add(folder, "a", "node.exe");

        var finding = await Scan(Low(folder));

        Assert.False(finding.Contents!.TakesEverything);
        Assert.NotEqual(ContentMode.Whole, finding.Contents.Mode);
    }

    [Theory]
    [InlineData(@"D:\Temp")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp\2")]
    public async Task TempElsewhere_OrOfASession_StillCounts(string temp)
    {
        _f.World.System.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        _f.World.System.Environment.SetKnownFolder(KnownFolder.UserTemp, temp);
        Add(temp + @"\discord-cache", "a", "node.exe");

        Assert.True((await Scan(Low(temp + @"\discord-cache"))).Contents!.TakesEverything);
    }

    [Theory]
    [InlineData("application")]
    [InlineData("quarantine")]
    public async Task ProtectedFolderInside_NothingMoves(string what)
    {
        Add(Folder, "a", @"inner\b");
        if (what == "application")
        {
            _f.World.System.Environment.SetKnownFolder(KnownFolder.ApplicationDirectory, Folder + @"\inner");
        }
        else
        {
            _f.World.Settings.Current.Returns(new AppSettings { QuarantineFolder = Folder + @"\inner" });
        }

        var item = Assert.Single((await Run(await Scan(Low(Folder)))).Items);

        Assert.Equal(RemovalStatus.Skipped, item.Status);
        Assert.Empty(_moves);
    }

    // S-12: with the quarantine switched off what appeared after the search is not erased - the whole record stays.
    [Fact]
    public async Task QuarantineOff_AFileWhichAppearedAfterTheSearch_KeepsTheFolderInQuarantine()
    {
        Add(Folder, "a");
        var finding = await Scan(Low(Folder));
        ImmutableArray<Finding> selected = [finding];
        var identities = PermanentDeleteGate.CaptureIdentities(selected, _f.Fs);
        Add(Folder, "new");

        var result = await _f.Executor(Guard()).ExecuteAsync(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice)
        {
            Consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, true), identities),
        }, Index(), cancellationToken: Ct);

        Assert.Equal(RemovalStatus.Quarantined, result.Items[0].Status);
        var kept = Assert.Single((await _f.World.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items));
        Assert.Equal(QuarantineItemState.InQuarantine, kept.State);
    }

    [Fact]
    public async Task TempSetToABroadFolder_NoException()
    {
        const string profile = @"C:\Users\u";
        _f.World.System.Environment.SetKnownFolder(KnownFolder.UserTemp, profile);
        Add(profile + @"\discord-cache", "a", "node.exe");

        var finding = await Scan(Low(profile + @"\discord-cache"));

        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
    }

    [Fact]
    public async Task EvidenceWhichDoesNotCoverTheContents_StaysAsItWas()
    {
        Add(Folder, "a");

        Assert.Equal(ContentMode.IfEmpty, (await Scan(Low(Folder, covers: false))).Contents!.Mode);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("exe")]
    [InlineData("shared")]
    [InlineData("marker")]
    public async Task SomethingOfAnotherInside_NotPlannedWhole(string what)
    {
        Add(Folder, "a", @"other\tool.dll");
        Plant(what);

        var finding = await Scan(Low(Folder));

        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
        Assert.NotEmpty(finding.Contents.Excluded);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("exe")]
    [InlineData("shared")]
    [InlineData("marker")]
    public async Task SomethingOfAnotherAppearedAfterTheSearch_NothingMoves(string what)
    {
        Add(Folder, "a", @"other\tool.dll");
        var finding = await Scan(Low(Folder));
        Assert.Equal(ContentMode.Whole, finding.Contents!.Mode);
        Plant(what);

        var item = Assert.Single((await Run(finding)).Items);

        Assert.Equal(RemovalStatus.Skipped, item.Status);
        Assert.Empty(_moves);
    }

    private void Plant(string what)
    {
        const string dll = Folder + @"\other\tool.dll";
        switch (what)
        {
            case "root":
                _foreign.Add(Program("Rival", root: Folder + @"\other"));
                break;
            case "exe":
                _foreign.Add(Program("Rival", exe: dll));
                break;
            case "shared":
                _f.Registry.AddValue(RegistryHive.LocalMachine, View, SharedFileData.SharedDllsKey, dll, RegistryValue.DWord(2));
                break;
            default:
                _f.Fs.AddFile(Folder + @"\other\" + QuarantineMarker.FileName, "x");
                break;
        }
    }

    [Theory]
    [InlineData("saves")]
    [InlineData("skipped")]
    [InlineData("otherTarget")]
    public async Task FindingInside_WhichIsNotPartOfTheFolder_NotPlannedWhole(string what)
    {
        Add(Folder, "a", @"inner\b");
        var inner = what switch
        {
            "saves" => Low(Folder + @"\inner", FindingGroup.Saves),
            "skipped" => Low(Folder + @"\inner").WithSkipReason(SkipReason.Create(SkipReasonKind.VolumeNotSupported)),
            _ => Low(Folder + @"\inner", owner: _f.Targets.All[1]),
        };

        var finding = await Scan(Low(Folder), inner); // findings of other owners are not nested: they are found by path

        Assert.NotEqual(ContentMode.Whole, finding.Contents!.Mode);
    }

    [Fact]
    public async Task LinkInside_GoesItself_ItsTargetIsNotTouched()
    {
        Add(Folder, "a");
        _f.Fs.AddFile(@"C:\Data\keep", "x").AddJunction(Folder + @"\link", @"C:\Data");

        await Run(await Scan(Low(Folder)));

        Assert.Equal([Folder], _moves);
        Assert.True(_f.Fs.Exists(@"C:\Data\keep"));
    }

    [Fact]
    public async Task Stop_DuringTheWalk_NothingMoves()
    {
        Add(Folder, "a", @"sub\b");
        var finding = await Scan(Low(Folder));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var result = await Run(finding, (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.ListQuarantineSource)
            {
                stop.Cancel();
            }
        }, stop.Token);

        Assert.Equal(RemovalStatus.NotExecuted, result.Items[0].Status);
        Assert.True(result.Cancelled);
        Assert.Empty(_moves);
    }

    [Fact]
    public async Task FileInUse_TheOtherSubfoldersStillGoWhole_AndOnlyItStays()
    {
        Add(Folder, "top", @"clean\node.exe", @"clean\b", @"busy\node.exe", @"busy\held", @"busy\deep\c");
        var finding = await Scan(Low(Folder));
        _f.Fs.MarkBusy(Folder + @"\busy\held");

        var item = Assert.Single((await Run(finding)).Items);

        Assert.Equal((RemovalStatus.Failed, "Partial"), (item.Status, item.ReasonCode));
        Assert.True(_f.Fs.Exists(Folder + @"\busy\held"));
        Assert.Equal([Folder + @"\busy\held"], Left(Folder));
        Assert.Contains(Folder + @"\clean", _moves);
        Assert.Contains(Folder + @"\busy\deep", _moves);
        Assert.Equal(1, _rechecks.Count);
    }

    [Fact]
    public async Task FileInUse_ACounterWhichGrewMeanwhile_StillKeepsItsFile()
    {
        Add(Folder, "lib.dll", "other", "held");
        var finding = await Scan(Low(Folder));
        _f.Fs.MarkBusy(Folder + @"\held");

        await Run(finding, (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move && path == Folder)
            {
                _f.Registry.AddValue(RegistryHive.LocalMachine, View, SharedFileData.SharedDllsKey, Folder + @"\lib.dll", RegistryValue.DWord(2));
            }
        });

        Assert.Equal([Folder + @"\held", Folder + @"\lib.dll"], Left(Folder).Order(StringComparer.Ordinal));
        // R6-1, S-18: why a part stayed is in the journal.
        Assert.Contains(_f.World.Journal.Entries, e => e.Kind == JournalActionKind.RemovalActionResult
            && e.Target?.Path == Folder + @"\lib.dll");
    }

    [Fact]
    public async Task FileInUse_StopBetweenTheParts_CountsElements()
    {
        Add(Folder, "held", @"one\a", @"one\b", @"two\c", @"two\d");
        var finding = await Scan(Low(Folder));
        _f.Fs.MarkBusy(Folder + @"\held");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var item = Assert.Single((await Run(finding, (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move && path == Folder + @"\one")
            {
                stop.Cancel();
            }
        }, stop.Token)).Items);

        // held, one + 2, two + 2 = 7 elements inside: "one" went with its two files.
        Assert.Equal((RemovalStatus.Failed, RemovalItemResult.StoppedPartly, 3, 4), (item.Status, item.ReasonCode, item.Moved, item.Remaining));
    }

    [Fact]
    public async Task FileInUse_SwappedBeforeItIsScheduledForTheReboot_IsNotScheduled()
    {
        Add(Folder, "held");
        var finding = await Scan(Low(Folder));
        _f.Fs.MarkBusy(Folder + @"\held");
        for (var folder = Folder; folder.Length > 3; folder = System.IO.Path.GetDirectoryName(folder)!)
        {
            _f.Fs.SetProtected(folder);
        }

        var renames = new FakePendingFileRenames(_f.Registry);
        var pending = new PendingRebootQuarantine(renames, new PendingRenameQueue(_f.Registry), _f.Fs, _f.World.System.Environment);
        var swap = new SwapAfterFailure(new FileRemovalHandler(), () => _f.Fs.ReleaseBusy(Folder + @"\held")
            .RemoveByAnotherProcess(Folder + @"\held").AddFile(Folder + @"\held", "new").MarkBusy(Folder + @"\held"));
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, Guard(), _f.World.CreateStore(),
            _f.World.Journal, [swap], new ListLogger<RemovalExecutor>(), pending);

        await executor.ExecuteAsync(new(_f.Targets, [finding]), Index(), cancellationToken: Ct);

        Assert.Empty(renames.Calls);
    }

    private sealed class SwapAfterFailure(IRemovalHandler inner, Action swap) : IRemovalHandler
    {
        public bool CanHandle(FindingTarget target) => inner.CanHandle(target);

        public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
        {
            var outcome = await inner.RemoveAsync(action, session);
            if (action.Kind == QuarantineItemKind.File)
            {
                swap();
            }

            return outcome;
        }
    }

    private List<string> Left(string folder) =>[.. _f.Fs.ListQuarantineSource(folder)
        .SelectMany(e => e.IsDirectory ? Left(e.Path) : [e.Path])];
}
