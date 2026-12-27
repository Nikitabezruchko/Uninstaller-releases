using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-035 through the scanner on fakes (S-17): .lnk of the target in the Start menu, on the desktop and in User Pinned.</summary>
public sealed class ShortcutLeftoverProviderTests
{
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static string Dir(ScanWorld world, KnownFolder folder, string relative = "") =>
        (world.Anchors.System.Environment.GetKnownFolder(folder) + (relative.Length == 0 ? "" : @"\" + relative)).TrimEnd('\\');

    private static string Pinned(ScanWorld world) =>
        Dir(world, KnownFolder.RoamingAppData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned");

    private static ShortcutLeftoverProvider Provider(ScanWorld world, IFileSystem? files = null) =>
        new(world.Anchors.System.Environment, files ?? world.Anchors.System.FileSystem, world.Anchors.Normalizer, new ListLogger<ShortcutLeftoverProvider>());

    private static List<string> Shortcuts(ScanResult result, FindingGroup group = FindingGroup.Shortcuts) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => ScanWorld.Text(f.Target).ToUpperInvariant()).Order(StringComparer.Ordinal)];

    private static List<string> Expect(params string[] items) => [.. items.Select(i => i.ToUpperInvariant()).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_EveryAreaOnce_OverlappingRoots_StartupSkipped_OnlyTheLnkWithItsSize()
    {
        using var world = NewWorld();
        var files = world.Anchors.Files;
        var bytes = ShortcutBytes.Build(Root + @"\old\zorbix.exe"); // the target is already gone
        var startMenu = Dir(world, KnownFolder.StartMenu, @"Programs\Zorbix");
        var pinned = Pinned(world) + @"\TaskBar";
        string[] own =
        [
            startMenu + @"\Zorbix.lnk",
            Dir(world, KnownFolder.CommonStartMenu, @"Programs\Zorbix.lnk"),
            Dir(world, KnownFolder.Desktop, "Zorbix.lnk"),
            pinned + @"\Zorbix.lnk",
        ];
        foreach (var path in own)
        {
            files.AddFile(path, bytes);
        }

        // The public desktop is the same folder as the user's one (overlapping roots): the file is still shown once.
        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.PublicDesktop, Dir(world, KnownFolder.Desktop));
        files.AddFile(Dir(world, KnownFolder.Startup, "Zorbix.lnk"), ShortcutBytes.Build(Exe))
            .AddFile(Dir(world, KnownFolder.CommonStartup, @"Sub\Zorbix.lnk"), ShortcutBytes.Build(Exe));
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, Provider(world));

        Assert.Equal(Expect(own), Shortcuts(result));
        Assert.All(ScanWorld.All(result), f =>
        {
            Assert.Equal(FindingGroup.Shortcuts, f.Group);
            Assert.Equal(bytes.Length, f.SizeBytes);
            Assert.IsType<FileSystemTarget>(f.Target);
            Assert.False(((FileSystemTarget)f.Target).IsDirectory);
            Assert.Equal(EvidenceKind.ShortcutTargetsProgramFile, Assert.Single(f.Evidence).Kind);
            Assert.Equal(Confidence.High, f.Confidence);
        });
    }

    [Fact]
    public async Task AC02_ForeignTarget_IconOrArgumentsOwn_UnknownTarget_DirectoryTarget_LinkFolder_NoFindings()
    {
        using var world = NewWorld();
        var files = world.Anchors.Files.AddFile(@"C:\Other\other.exe").AddFile(@"C:\Docs\readme.txt").AddDirectory(@"C:\Other\Linked");
        var menu = Dir(world, KnownFolder.StartMenu, "Programs");
        files.AddFile(menu + @"\Zorbix.lnk", ShortcutBytes.Build(@"C:\Other\other.exe"))
            // icon / arguments / working folder mention the own exe: they prove nothing
            .AddFile(menu + @"\Icon.lnk", ShortcutBytes.Build(@"C:\Docs\readme.txt", trailing: Exe + " --icon " + Root))
            .AddFile(menu + @"\Unknown.lnk", ShortcutBytes.Build(null, trailing: Exe))
            .AddFile(menu + @"\Folder.lnk", ShortcutBytes.Build(Root)) // a directory
            .AddFile(menu + @"\Broken.lnk", [1, 2, 3])
            // a folder link in the menu: never entered, the own shortcut behind it is not read
            .AddFile(@"C:\Elsewhere\Zorbix.lnk", ShortcutBytes.Build(Exe))
            .AddJunction(menu + @"\Junction", @"C:\Elsewhere");
        var recording = new RecordingFileSystem(world.Anchors.System.FileSystem);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, recording));

        Assert.Empty(ScanWorld.All(result));
        Assert.DoesNotContain(recording.Calls, c => c.Path.StartsWith(@"C:\Elsewhere", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC03_FullViewerRoot_OnlyOwnFound_Viewer2UnknownVariableLinkWindowsAndNestedInstallNot()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\v2.exe").AddFile(@"C:\Windows\notepad.exe").AddFile(@"C:\Elsewhere\x.exe")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Elsewhere");
        var menu = Dir(world, KnownFolder.Desktop);
        foreach (var (name, target) in new[]
        {
            ("own", @"C:\Program Files\Viewer\bin\v.exe"), ("neighbour", @"C:\Program Files\Viewer2\v2.exe"),
            ("unknown", @"%UNKNOWN%\v.exe"), ("link", @"C:\Program Files\Viewer\lnk\x.exe"), ("windows", @"C:\Windows\notepad.exe"),
            ("relative", @"bin\v.exe"), ("root", @"C:\Program Files\Viewer"),
        })
        {
            world.Anchors.Files.AddFile($@"{menu}\{name}.lnk", ShortcutBytes.Build(target));
        }

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect(menu + @"\own.lnk"), Shortcuts(result));
        Assert.Empty(Shortcuts(result, FindingGroup.Skipped));
    }

    [Fact]
    public async Task AC03_NestedForeignInstall_ReducedRoot_NothingOffered()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        world.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        world.Anchors.Files.AddFile(Dir(world, KnownFolder.Desktop, "a.lnk"), ShortcutBytes.Build(@"C:\Program Files\Viewer\readme.txt"))
            .AddFile(Dir(world, KnownFolder.Desktop, "b.lnk"), ShortcutBytes.Build(@"C:\Program Files\Viewer\plugins\inner\inner.exe"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(Shortcuts(result));
    }

    [Fact]
    public async Task AC03_F082_AnotherProgramSharesTheRoot_ShownAsSkippedNotSelectable()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(Dir(world, KnownFolder.Desktop, "Viewer.lnk"), ShortcutBytes.Build(@"C:\Program Files\Viewer\viewer.exe"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(Shortcuts(result));
        var skipped = Assert.Single(ScanWorld.All(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task AC04_UnreadableEntryBeforeOwn_OwnFound_ThenCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var files = world.Anchors.Files;
        var desktop = Dir(world, KnownFolder.Desktop);
        files.AddFile(desktop + @"\a\locked.lnk", ShortcutBytes.Build(Exe)).DenyAccess(desktop + @"\a");
        files.AddFile(desktop + @"\b.lnk", ShortcutBytes.Build(Exe)).DenyAccess(desktop + @"\b.lnk");
        files.AddFile(desktop + @"\Zorbix.lnk", ShortcutBytes.Build(Exe));
        for (var i = 0; i < 300; i++)
        {
            files.AddFile($@"{desktop}\more\{i}.lnk", ShortcutBytes.Build($@"C:\Apps\{i}.exe"));
        }

        var recording = new RecordingFileSystem(world.Anchors.System.FileSystem);
        var provider = Provider(world, recording);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(Expect(desktop + @"\Zorbix.lnk"), Shortcuts(result));
        Assert.All(recording.Calls, c => Assert.Contains(c.Operation, new[] { "GetQuarantineSource", "EnumerateDirectory", "ReadAllBytes" }));

        using var cts = new CancellationTokenSource();
        var watch = new Stopwatch();
        recording.OnEnumerate = _ =>
        {
            if (!cts.IsCancellationRequested)
            {
                watch.Start();
                cts.Cancel();
            }
        };
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ScanAsync(context, cts.Token));
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Parser_UnicodeOnlyPath_Read_AnsiNonAsciiAndTruncated_Null()
    {
        Assert.Equal(@"C:\Программы\a.exe", ShortcutFile.ReadTarget(ShortcutBytes.Build(@"C:\Программы\a.exe", unicodeOnly: true)));
        Assert.Null(ShortcutFile.ReadTarget(ShortcutBytes.Build(@"C:\Программы\a.exe")[..140]));
        Assert.Equal(Exe, ShortcutFile.ReadTarget(ShortcutBytes.Build(Exe)));
        Assert.Null(ShortcutFile.ReadTarget(ShortcutBytes.Build(null)));
    }

    [Fact]
    public async Task S01_ForceNoLinkInfoOrAdvertisedShortcut_ToOwnExe_NoFinding()
    {
        using var world = NewWorld();
        var desktop = Dir(world, KnownFolder.Desktop);
        world.Anchors.Files.AddFile(desktop + @"\NoInfo.lnk", ShortcutBytes.Build(Exe, extraFlags: 0x100))
            .AddFile(desktop + @"\Darwin.lnk", ShortcutBytes.Build(Exe, extraFlags: 0x1000))
            .AddFile(desktop + @"\Plain.lnk", ShortcutBytes.Build(Exe));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect(desktop + @"\Plain.lnk"), Shortcuts(result));
    }

    [Fact]
    public async Task S03_ShortcutToSystemInstaller_ForAnMsiProgram_NoFinding()
    {
        using var world = new ScanWorld();
        world.Anchors.Files.AddFile(Exe).AddFile(@"C:\Windows\System32\msiexec.exe");
        world.Anchors.Add("z", "Zorbix", Root, icon: Exe, uninstall: "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}");
        world.Anchors.Files.AddFile(Dir(world, KnownFolder.Desktop, "Uninstall.lnk"), ShortcutBytes.Build(@"C:\Windows\System32\msiexec.exe"))
            .AddFile(Dir(world, KnownFolder.Desktop, "Own.lnk"), ShortcutBytes.Build(Exe));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect(Dir(world, KnownFolder.Desktop, "Own.lnk")), Shortcuts(result));
    }

    [Fact]
    public async Task S14_AnotherProgramAppearsAfterTheScanWithTheRoot_Skipped_NothingMoved()
    {
        using var world = NewWorld();
        var lnk = Dir(world, KnownFolder.Desktop, "Zorbix.lnk");
        world.Anchors.Files.AddFile(lnk, ShortcutBytes.Build(Exe));
        var targets = await world.CaptureAsync("z");
        var found = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world))));
        Assert.Equal(FindingGroup.Shortcuts, found.Group);

        // Later a foreign program claims the same root; the removal builds a fresh index (S-14).
        world.Anchors.Add("late", "Late Tool", Root, icon: Exe);
        var fresh = await world.Anchors.IndexAsync(targets);
        var before = world.Anchors.System.FileSystem.Exists(lnk);
        var skipped = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world))));

        Assert.True(before);
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.NotNull(fresh);
    }
}
