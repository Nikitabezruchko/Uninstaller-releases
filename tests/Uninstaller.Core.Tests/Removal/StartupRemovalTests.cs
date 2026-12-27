using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Scanning;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-034 FR-4/FR-7 on the real executor with fakes (S-17): a StartupApproved mark goes only after its source, only as its pair.</summary>
public sealed class StartupRemovalTests
{
    private const string ApprovedRun = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedFolder = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string StartupDir = @"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
    private const string Lnk = StartupDir + @"\Discord.lnk";
    private static readonly byte[] Disabled = [3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];

    private readonly RemovalFixture _f = new();

    private static string Hex(byte[] bytes) => StartupLocations.Hex(new RegistryValueBytes(3, [.. bytes]));

    private Finding Mark(string key, string name, string source, byte[]? bytes = null)
    {
        var evidence = new Evidence(EvidenceKind.StartupMark, Confidence.High, _f.Targets.Primary.Program, $@"HKCU\{key}\{name}",
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.ValueName, name), new(EvidenceDataKeys.SourceLocation, source),
             new(EvidenceDataKeys.MarkBytes, Hex(bytes ?? Disabled))]);
        var target = new RegistryValueTarget(_f.World.Key($@"HKCU\{key}"), name);
        return Finding.Create(new Candidate(target, FindingGroup.Startup, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Finding Shortcut(string path = Lnk)
    {
        var evidence = new Evidence(EvidenceKind.ShortcutTargetsProgramFile, Confidence.High, _f.Targets.Primary.Program, path,
            [new(EvidenceDataKeys.ShortcutTarget, Exe)]);
        var target = new FileSystemTarget(_f.Normalizer.Normalize(path, PathInputKind.Literal).Value!, IsDirectory: false);
        return Finding.Create(new Candidate(target, FindingGroup.Startup, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private void Arrange(string command = $"\"{Exe}\" --hidden")
    {
        _f.Registry.AddValue(Cu, View, RemovalFixture.Run, "Discord", RegistryValue.String(command))
            .AddValue(Cu, View, ApprovedRun, "Discord", RegistryValue.Binary(Disabled));
    }

    private Task<RemovalSummary> Run(IRemovalHandler? handler = null, params Finding[] items) =>
        _f.Executor(handler: handler).ExecuteAsync(new(_f.Targets, [.. items]), Index(), cancellationToken: Ct);

    private static RemovalStatus Status(RemovalSummary summary, int index) => summary.Items[index].Status;

    private bool Has(string key, string name) => _f.Registry.GetValueBytes(Cu, View, key, name) is not null;

    [Fact]
    public async Task AC02_SourceAndMark_BothMoved_MarkListedFirstStillGoesAfterTheSource()
    {
        Arrange();

        var summary = await Run(null, Mark(ApprovedRun, "Discord", RemovalFixture.Run), _f.Reg(RemovalFixture.Run, "Discord"));

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Quarantined, (string?)null), (i.Status, i.ReasonCode)));
        Assert.False(Has(RemovalFixture.Run, "Discord"));
        Assert.False(Has(ApprovedRun, "Discord"));
    }

    [Fact]
    public async Task AC02_SourceNotSelected_MarkStays_NothingChanges()
    {
        Arrange();
        var before = _f.World.Mutations.All.Count;

        var summary = await Run(null, Mark(ApprovedRun, "Discord", RemovalFixture.Run));

        Assert.Equal((RemovalStatus.Skipped, "SourceKept"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.True(Has(ApprovedRun, "Discord"));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    [Fact]
    public async Task AC02_SourceSkippedAsRedirected_MarkStays()
    {
        Arrange(@"""C:\Other\other.exe"" ""C:\Users\u\AppData\Roaming\Discord\Discord.exe""");

        var summary = await Run(null, _f.Reg(RemovalFixture.Run, "Discord"), Mark(ApprovedRun, "Discord", RemovalFixture.Run));

        Assert.Equal((RemovalStatus.Skipped, "S-08"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal((RemovalStatus.Skipped, "SourceKept"), (summary.Items[1].Status, summary.Items[1].ReasonCode));
        Assert.True(Has(RemovalFixture.Run, "Discord"));
        Assert.True(Has(ApprovedRun, "Discord"));
    }

    [Fact]
    public async Task AC02_MarkChangedAfterTheSearch_StaysEvenThoughTheSourceWentAway()
    {
        Arrange();
        _f.Registry.SetValue(Cu, View, ApprovedRun, "Discord", RegistryValue.Binary([2, 0, 0, 0, 9, 9, 9, 9, 9, 9, 9, 9]));

        var summary = await Run(null, _f.Reg(RemovalFixture.Run, "Discord"), Mark(ApprovedRun, "Discord", RemovalFixture.Run));

        Assert.Equal(RemovalStatus.Quarantined, Status(summary, 0));
        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (summary.Items[1].Status, summary.Items[1].ReasonCode));
        Assert.True(Has(ApprovedRun, "Discord"));
    }

    [Fact]
    public async Task AC02_NewSourceOfTheSameNameAppearsAfterTheSourceWasMoved_MarkStays()
    {
        Arrange();
        var handler = new RecreatingHandler(() => _f.Registry.AddValue(Cu, View, RemovalFixture.Run, "Discord", RegistryValue.String("\"C:\\New\\n.exe\"")));

        var summary = await Run(handler, _f.Reg(RemovalFixture.Run, "Discord"), Mark(ApprovedRun, "Discord", RemovalFixture.Run));

        Assert.Equal(RemovalStatus.Quarantined, Status(summary, 0));
        Assert.Equal((RemovalStatus.Skipped, "SourceKept"), (summary.Items[1].Status, summary.Items[1].ReasonCode));
        Assert.True(Has(ApprovedRun, "Discord"));
    }

    [Fact]
    public async Task AC02_MarkOfAnotherKindOrAnotherPlace_ForARunSource_Stays()
    {
        Arrange();
        _f.Registry.AddValue(Cu, View, ApprovedFolder, "Discord", RegistryValue.Binary(Disabled));

        // The evidence says the pair lives in another key than the one derived from the mark's scope and kind.
        var summary = await Run(null, _f.Reg(RemovalFixture.Run, "Discord"), Mark(ApprovedFolder, "Discord", RemovalFixture.Run));

        Assert.Equal(RemovalStatus.Skipped, Status(summary, 1));
        Assert.True(Has(ApprovedFolder, "Discord"));
    }

    [Fact]
    public async Task AC02_ShortcutMovedBeforeItsMark_BothQuarantined()
    {
        _f.World.System.Environment.SetKnownFolder(KnownFolder.Startup, StartupDir);
        _f.Fs.AddFile(Exe).AddFile(Lnk, ShortcutBytes.Build(Exe));
        _f.Registry.AddValue(Cu, View, ApprovedFolder, "Discord.lnk", RegistryValue.Binary(Disabled));

        var summary = await Run(null, Mark(ApprovedFolder, "Discord.lnk", Lnk), Shortcut());

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.False(_f.Fs.Exists(Lnk));
        Assert.True(_f.Fs.Exists(Exe));
        Assert.False(Has(ApprovedFolder, "Discord.lnk"));
    }

    [Fact]
    public async Task AC02_ShortcutChangedOrNotSelected_MarkStays()
    {
        _f.World.System.Environment.SetKnownFolder(KnownFolder.Startup, StartupDir);
        _f.Fs.AddFile(Lnk, ShortcutBytes.Build(@"C:\Other\other.exe")).AddFile(@"C:\Other\other.exe");
        _f.Registry.AddValue(Cu, View, ApprovedFolder, "Discord.lnk", RegistryValue.Binary(Disabled));

        var changed = await Run(null, Shortcut(), Mark(ApprovedFolder, "Discord.lnk", Lnk));
        var alone = await Run(null, Mark(ApprovedFolder, "Discord.lnk", Lnk));

        Assert.Equal("ObjectChanged", changed.Items[0].ReasonCode);
        Assert.Equal("SourceKept", changed.Items[1].ReasonCode);
        Assert.Equal("SourceKept", alone.Items[0].ReasonCode);
        Assert.True(_f.Fs.Exists(Lnk));
        Assert.True(Has(ApprovedFolder, "Discord.lnk"));
    }

    [Fact]
    public async Task AC02_ShortcutCannotBeMoved_BusyOrWaitingForReboot_MarkStaysAndBothStayInPlace()
    {
        _f.World.System.Environment.SetKnownFolder(KnownFolder.Startup, StartupDir);
        _f.Fs.AddFile(Lnk, ShortcutBytes.Build(Exe)).MarkBusy(Lnk);
        _f.Registry.AddValue(Cu, View, ApprovedFolder, "Discord.lnk", RegistryValue.Binary(Disabled));

        var summary = await Run(null, Shortcut(), Mark(ApprovedFolder, "Discord.lnk", Lnk));

        Assert.NotEqual(RemovalStatus.Quarantined, Status(summary, 0));
        Assert.Equal((RemovalStatus.Skipped, "SourceKept"), (summary.Items[1].Status, summary.Items[1].ReasonCode));
        Assert.True(_f.Fs.Exists(Lnk));
        Assert.True(Has(ApprovedFolder, "Discord.lnk"));
    }

    [Fact]
    public async Task AC05_AccessClosedAfterTheSearch_SourceKeyOrMarkKey_NothingIsMoved()
    {
        Arrange();
        _f.Registry.DenyAccess(Cu, View, RemovalFixture.Run);

        var sourceDenied = await Run(null, _f.Reg(RemovalFixture.Run, "Discord"), Mark(ApprovedRun, "Discord", RemovalFixture.Run));

        Assert.All(sourceDenied.Items, i => Assert.NotEqual(RemovalStatus.Quarantined, i.Status));
        Assert.True(Has(ApprovedRun, "Discord"));

        var again = new RemovalFixture();
        again.Registry.AddValue(Cu, View, RemovalFixture.Run, "Discord", RegistryValue.String($"\"{Exe}\""))
            .AddValue(Cu, View, ApprovedRun, "Discord", RegistryValue.Binary(Disabled));
        again.Registry.DenyAccess(Cu, View, ApprovedRun);
        var evidence = new Evidence(EvidenceKind.StartupMark, Confidence.High, again.Targets.Primary.Program, "x",
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.ValueName, "Discord"),
             new(EvidenceDataKeys.SourceLocation, RemovalFixture.Run), new(EvidenceDataKeys.MarkBytes, Hex(Disabled))]);
        var mark = Finding.Create(new Candidate(new RegistryValueTarget(again.World.Key($@"HKCU\{ApprovedRun}"), "Discord"), FindingGroup.Startup, [evidence]),
            again.Targets.Primary, again.Targets);

        var markDenied = await again.Executor().ExecuteAsync(new(again.Targets, [again.Reg(RemovalFixture.Run, "Discord"), mark]), again.Index, cancellationToken: Ct);

        Assert.Equal(RemovalStatus.Quarantined, Status(markDenied, 0));
        Assert.NotEqual(RemovalStatus.Quarantined, Status(markDenied, 1));
    }

    [Fact]
    public async Task FR1_RunCommandRecheck_StrictRule_AmbiguousOrForeignCommandIsNotOwn()
    {
        Arrange($"{Exe} /s");
        Assert.Equal(RemovalStatus.Quarantined, Status(await Run(null, _f.Reg(RemovalFixture.Run, "Discord")), 0));

        _f.Registry.AddValue(Cu, View, RemovalFixture.Run, "Discord", RegistryValue.String($"{Exe} /s C:\\Other\\other.exe"));
        var ambiguous = await Run(null, _f.Reg(RemovalFixture.Run, "Discord"));

        Assert.Equal((RemovalStatus.Skipped, "S-08"), (ambiguous.Items[0].Status, ambiguous.Items[0].ReasonCode));
        Assert.True(Has(RemovalFixture.Run, "Discord"));
    }

    private sealed class RecreatingHandler(Action afterSource) : IRemovalHandler
    {
        private readonly FileRemovalHandler _files = new();
        private readonly RegistryRemovalHandler _registry = new();

        public bool CanHandle(FindingTarget target) => _files.CanHandle(target) || _registry.CanHandle(target);

        public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
        {
            var result = await (_files.CanHandle(action.Target) ? _files : (IRemovalHandler)_registry).RemoveAsync(action, session);
            if (result.Status == RemovalStatus.Quarantined && action.Target is RegistryValueTarget { ValueName: "Discord" } v
                && v.Key.PhysicalSubKey.EndsWith(@"\Run", StringComparison.OrdinalIgnoreCase) && !v.Key.PhysicalSubKey.Contains("StartupApproved", StringComparison.OrdinalIgnoreCase))
            {
                afterSource();
            }

            return result;
        }
    }

    [Fact]
    public async Task S06_OwnExeWithAnotherInstalledProgramsFileAppendedAfterTheSearch_NotMoved()
    {
        var other = new IndexedProgram(new ProgramId("reg:OtherApp"), "OtherApp", null, [new NormalizedPath(@"C:\", ["Program Files", "OtherApp"])],
            [], [], [], NameProfile.Create("OtherApp", null, []));
        Arrange($"\"{Exe}\" -jar \"C:\\Program Files\\OtherApp\\app.jar\"");
        var index = new ForeignInstallIndex(_f.Targets, 1, [other], PathTrie.Build([other]), []);

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [_f.Reg(RemovalFixture.Run, "Discord")]), index, cancellationToken: Ct);

        Assert.Equal((RemovalStatus.Skipped, "S-06"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.True(Has(RemovalFixture.Run, "Discord"));
    }
}
