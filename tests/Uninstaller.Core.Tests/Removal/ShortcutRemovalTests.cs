using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Scanning;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-035 FR-6 on the real executor with fakes (S-17): the shortcut is re-read before it is moved to quarantine.</summary>
public sealed class ShortcutRemovalTests
{
    private const string Lnk = @"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Discord.lnk";
    private const string Other = @"C:\Program Files\Other\other.exe";

    private readonly RemovalFixture _f = new();

    private Finding Shortcut(string stored = Exe)
    {
        var evidence = new Evidence(EvidenceKind.ShortcutTargetsProgramFile, Confidence.High, _f.Targets.Primary.Program, Lnk,
            [new(EvidenceDataKeys.ShortcutTarget, stored)]);
        var path = _f.Normalizer.Normalize(Lnk, PathInputKind.Literal).Value!;
        var target = new FileSystemTarget(path, IsDirectory: false);
        return Finding.Create(new Candidate(target, FindingGroup.Shortcuts, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    // The program's root is fully trusted (F-027): the index must know the target.
    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private async Task<RemovalItemResult> Run(Finding finding)
    {
        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [finding]), Index(), cancellationToken: Ct);
        return Assert.Single(summary.Items);
    }

    [Fact]
    public async Task AC05_StillPointsAtTheOwnExe_OnlyTheLnkGoesToQuarantine_TargetStays()
    {
        _f.Fs.AddFile(Exe).AddFile(Lnk, ShortcutBytes.Build(Exe));

        var result = await Run(Shortcut());

        Assert.Equal((RemovalStatus.Quarantined, (string?)null), (result.Status, result.ReasonCode));
        Assert.False(_f.Fs.Exists(Lnk));
        Assert.True(_f.Fs.Exists(Exe));
    }

    [Fact]
    public async Task AC05_TargetGoneAfterUninstall_StillOwn_Quarantined()
    {
        _f.Fs.AddFile(Lnk, ShortcutBytes.Build(Exe));

        Assert.Equal(RemovalStatus.Quarantined, (await Run(Shortcut())).Status);
    }

    [Fact]
    public async Task AC05_RedirectedToAnotherProgram_Skipped_NothingChanges()
    {
        _f.Fs.AddFile(Other).AddFile(Lnk, ShortcutBytes.Build(Other));
        var before = _f.World.Mutations.All.Count;

        var result = await Run(Shortcut());

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (result.Status, result.ReasonCode));
        Assert.True(_f.Fs.Exists(Lnk));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    [Fact]
    public async Task AC05_TargetNoLongerReadable_ReplacedByAnotherExeInTheOwnFolder_OrAccessClosed_Skipped()
    {
        _f.Fs.AddFile(Lnk, ShortcutBytes.Build(null));
        Assert.Equal("ObjectChanged", (await Run(Shortcut())).ReasonCode);

        // The stored target changed even though it is still inside the program's own folder: it is no longer the bound one.
        _f.Fs.AddFile(Lnk.Replace("Discord.lnk", "Second.lnk"), ShortcutBytes.Build(App + @"\other.exe"));
        var changed = await Run(Shortcut() is var f ? WithPath(f, Lnk.Replace("Discord.lnk", "Second.lnk")) : f);
        Assert.Equal("ObjectChanged", changed.ReasonCode);

        _f.Fs.AddFile(Lnk, ShortcutBytes.Build(Exe)).DenyAccess(Lnk);
        var denied = await Run(Shortcut());
        Assert.NotEqual(RemovalStatus.Quarantined, denied.Status);
        Assert.True(_f.Fs.Exists(Lnk));
    }

    [Fact]
    public async Task S13_ShortcutReplacedByALink_NotFollowedNotRemovedAsShortcut()
    {
        _f.Fs.AddFile(Exe).AddFile(@"C:\Elsewhere\Discord.lnk", ShortcutBytes.Build(Exe)).AddJunction(Lnk, @"C:\Elsewhere");

        var result = await Run(Shortcut());

        Assert.NotEqual(RemovalStatus.Quarantined, result.Status);
        Assert.True(_f.Fs.Exists(@"C:\Elsewhere\Discord.lnk"));
    }

    private Finding WithPath(Finding source, string path)
    {
        var evidence = new Evidence(EvidenceKind.ShortcutTargetsProgramFile, Confidence.High, _f.Targets.Primary.Program, path,
            [new(EvidenceDataKeys.ShortcutTarget, Exe)]);
        var target = new FileSystemTarget(_f.Normalizer.Normalize(path, PathInputKind.Literal).Value!, IsDirectory: false);
        return Finding.Create(new Candidate(target, FindingGroup.Shortcuts, [evidence]), source.Owner, _f.Targets);
    }
}
