using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-034 through the scanner on fakes (S-17): Run/RunOnce values, Startup-folder shortcuts and StartupApproved marks.</summary>
public sealed class StartupLeftoverProviderTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryView V64 = RegistryView.Registry64;
    private const RegistryView V32 = RegistryView.Registry32;
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnce = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private static readonly byte[] Disabled = [3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static string Folder(ScanWorld world, KnownFolder folder) => world.Anchors.System.Environment.GetKnownFolder(folder)!.TrimEnd('\\');

    private static StartupLeftoverProvider Provider(ScanWorld world, IRegistry? registry = null, IFileSystem? files = null) =>
        new(registry ?? world.Anchors.System.Registry, files ?? world.Anchors.System.FileSystem, world.Anchors.System.Environment,
            world.Anchors.Normalizer, new ListLogger<StartupLeftoverProvider>());

    private static List<string> Expect(params string[] items) => [.. items.Select(i => i.ToUpperInvariant()).Order(StringComparer.Ordinal)];

    private static List<string> Rows(ScanResult result, FindingGroup group = FindingGroup.Startup) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => (f.Target switch
        {
            RegistryValueTarget v => $@"{v.Key.Hive}\{v.Key.PhysicalSubKey}|{v.ValueName}",
            var other => ScanWorld.Text(other),
        }).ToUpperInvariant()).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_OwnRunAndRunOnceInDifferentViews_TwoShortcuts_ForeignCommandWithOwnPathInArguments_FourExactRows()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var cu = Folder(world, KnownFolder.Startup);
        var common = Folder(world, KnownFolder.CommonStartup);
        world.Anchors.Files.AddFile(cu + @"\Zorbix.lnk", ShortcutBytes.Build(Exe)).AddFile(common + @"\Zorbix Helper.lnk", ShortcutBytes.Build(Exe));
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V64, Run, "Zorbix", RegistryValue.String($"\"{Exe}\" --tray"))
            .AddValue(Lm, V32, RunOnce, "ZorbixOnce", RegistryValue.String($"\"{Exe}\""))
            // foreign program with the own path in its arguments, the own name only, an ambiguous unquoted path, a second exe in the line
            .AddValue(Cu, V64, Run, "Other", RegistryValue.String($"\"C:\\Other\\other.exe\" \"{Exe}\""))
            .AddValue(Cu, V64, Run, "Zorbix Updater", RegistryValue.String(@"C:\Other\other.exe"))
            .AddValue(Cu, V64, Run, "Spaced", RegistryValue.String(Exe))
            .AddValue(Cu, V64, Run, "Wrapped", RegistryValue.String($"cmd.exe /c \"{Exe}\""));
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, Provider(world));

        Assert.Equal(Expect(
            $@"{Lm}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run|Zorbix",
            $@"{Lm}\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce|ZorbixOnce",
            cu + @"\Zorbix.lnk", common + @"\Zorbix Helper.lnk"), Rows(result));
        Assert.All(ScanWorld.All(result), f => Assert.Equal(Confidence.High, f.Confidence));
        Assert.DoesNotContain(ScanWorld.All(result), f => f.Target is RegistryKeyTarget);
    }

    [Fact]
    public async Task AC01_ShortcutFoundAgainByAnotherProvider_StaysOneRowInStartup()
    {
        using var world = NewWorld();
        var lnk = Folder(world, KnownFolder.Startup) + @"\Zorbix.lnk";
        world.Anchors.Files.AddFile(lnk, ShortcutBytes.Build(Exe));
        var targets = await world.CaptureAsync("z");
        var path = world.Anchors.Normalizer.Normalize(lnk, PathInputKind.Literal).Value!;
        var again = new Candidate(new FileSystemTarget(path, IsDirectory: false), FindingGroup.Files,
            [new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, targets.Primary.Program, lnk, [new(EvidenceDataKeys.Name, "Zorbix")])]);

        var result = await world.ScanAsync(targets, new TestProvider("files-again", again), Provider(world));

        var row = Assert.Single(ScanWorld.All(result), f => f.Target is FileSystemTarget { IsDirectory: false } t && t.Path.Value.EndsWith("Zorbix.lnk", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(FindingGroup.Startup, row.Group);
        Assert.Contains(row.Evidence, e => e.Kind == EvidenceKind.ShortcutTargetsProgramFile);
    }

    [Fact]
    public async Task AC02_OnlyUnambiguousPairsGiveMarks_OrphanForeignRunOnceOtherScopeAndOtherKindAreSkipped()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var lnk = Folder(world, KnownFolder.Startup) + @"\Zorbix.lnk";
        world.Anchors.Files.AddFile(lnk, ShortcutBytes.Build(Exe));
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V32, Run, "Z32", RegistryValue.String($"\"{Exe}\""))
            .AddValue(Lm, V32, RunOnce, "Once", RegistryValue.String($"\"{Exe}\""))
            .AddValue(Lm, V64, Run, "Other", RegistryValue.String(@"C:\Other\other.exe"));
        registry.AddValue(Lm, V64, $@"{Approved}\Run32", "Z32", RegistryValue.Binary(Disabled))         // the pair
            .AddValue(Cu, V64, $@"{Approved}\StartupFolder", "Zorbix.lnk", RegistryValue.Binary(Disabled)) // the pair (user scope)
            .AddValue(Lm, V64, $@"{Approved}\Run32", "Ghost", RegistryValue.Binary(Disabled))            // orphan
            .AddValue(Lm, V64, $@"{Approved}\Run32", "Once", RegistryValue.Binary(Disabled))             // RunOnce is not Run
            .AddValue(Lm, V64, $@"{Approved}\Run", "Z32", RegistryValue.Binary(Disabled))                // another kind
            .AddValue(Cu, V64, $@"{Approved}\Run32", "Z32", RegistryValue.Binary(Disabled))              // another scope
            .AddValue(Lm, V64, $@"{Approved}\Run", "Other", RegistryValue.Binary(Disabled))              // foreign source
            .AddValue(Lm, V64, $@"{Approved}\StartupFolder", "Zorbix.lnk", RegistryValue.Binary(Disabled)); // the common folder has no such .lnk

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        var marks = Rows(result).Where(r => r.Contains("STARTUPAPPROVED", StringComparison.Ordinal)).ToList();
        Assert.Equal(Expect(
            $@"{Lm}\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32|Z32",
            $@"{Cu}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder|Zorbix.lnk"), marks);
        var mark = Assert.Single(ScanWorld.All(result), f => f.Evidence.Any(e => e.Kind == EvidenceKind.StartupMark)
            && ScanWorld.Text(f.Target).Contains("Run32", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Confidence.High, mark.Confidence);
    }

    [Fact]
    public async Task AC02_UnknownMarkFormat_NotOffered()
    {
        using var world = NewWorld();
        world.Anchors.System.Registry.AddValue(Lm, V64, Run, "Zorbix", RegistryValue.String($"\"{Exe}\""))
            .AddValue(Lm, V64, $@"{Approved}\Run", "Zorbix", RegistryValue.String("disabled"));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect($@"{Lm}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run|Zorbix"), Rows(result));
    }

    [Fact]
    public async Task AC03_FullViewerRoot_OnlyOwnFound_Viewer2UnknownVariableLinkWindowsRelativeAndDirectoryNot()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\v2.exe").AddFile(@"C:\Windows\notepad.exe").AddFile(@"C:\Elsewhere\x.exe")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Elsewhere").AddDirectory(@"C:\Program Files\Viewer\dir.exe");
        var registry = world.Anchors.System.Registry;
        foreach (var (name, command) in new[]
        {
            ("own", "\"C:\\Program Files\\Viewer\\bin\\v.exe\""), ("neighbour", "\"C:\\Program Files\\Viewer2\\v2.exe\""),
            ("unknown", "\"%UNKNOWN%\\v.exe\""), ("link", "\"C:\\Program Files\\Viewer\\lnk\\x.exe\""), ("windows", "\"C:\\Windows\\notepad.exe\""),
            ("relative", "\"bin\\v.exe\""), ("dir", "\"C:\\Program Files\\Viewer\\dir.exe\""), ("variable", "\"%ProgramFiles%\\Viewer\\v.exe\""),
        })
        {
            registry.AddValue(Cu, V64, Run, name, RegistryValue.String(command));
        }

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect($@"{Cu}\{Run}|own"), Rows(result));
        Assert.Empty(Rows(result, FindingGroup.Skipped));
    }

    [Fact]
    public async Task AC03_NestedForeignInstall_NothingOffered_AndF082ConflictIsShownAsSkipped()
    {
        using var nested = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        nested.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        nested.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        nested.Anchors.System.Registry.AddValue(Cu, V64, Run, "a", RegistryValue.String("\"C:\\Program Files\\Viewer\\readme.exe\""))
            .AddValue(Cu, V64, Run, "b", RegistryValue.String("\"C:\\Program Files\\Viewer\\plugins\\inner\\inner.exe\""));
        Assert.Empty(Rows(await nested.ScanAsync(await nested.CaptureAsync("v"), Provider(nested))));

        using var shared = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        shared.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        shared.Anchors.System.Registry.AddValue(Cu, V64, Run, "Viewer", RegistryValue.String("\"C:\\Program Files\\Viewer\\viewer.exe\""));

        var result = await shared.ScanAsync(await shared.CaptureAsync("v"), Provider(shared));

        Assert.Empty(Rows(result));
        var skipped = Assert.Single(ScanWorld.All(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task AC04_UnreadableEntriesBeforeOwn_OwnFound_ThenCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        var startup = Folder(world, KnownFolder.Startup);
        world.Anchors.Files.AddFile(startup + @"\a.lnk", ShortcutBytes.Build(Exe)).DenyAccess(startup + @"\a.lnk")
            .AddFile(startup + @"\Zorbix.lnk", ShortcutBytes.Build(Exe));
        // The user's Run (read first) is closed; the own value lives in the machine's one, read after it.
        registry.AddValue(Cu, V64, Run, "locked", RegistryValue.String($"\"{Exe}\"")).DenyAccess(Cu, V64, Run);
        registry.AddValue(Lm, V64, Run, "Zorbix", RegistryValue.String($"\"{Exe}\""));
        for (var i = 0; i < 300; i++)
        {
            registry.AddValue(Lm, V64, Run, $"app{i}", RegistryValue.String($"\"C:\\Apps\\app{i}.exe\""));
        }

        var recording = new RecordingRegistry(registry);
        var provider = Provider(world, recording);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(Expect($@"{Lm}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run|Zorbix", startup + @"\Zorbix.lnk"), Rows(result));
        Assert.All(recording.Calls, c => Assert.Contains(c.Operation, new[] { "GetKeyInfo", "GetValueNames", "GetValue", "GetValueBytes" }));

        using var cts = new CancellationTokenSource();
        var watch = new Stopwatch();
        recording.OnCall = (_, _) =>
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

    [Theory]
    [InlineData("\"C:\\Program Files\\Zorbix\\zorbix.exe\" --a \"C:\\x.exe\"", "C:\\Program Files\\Zorbix\\zorbix.exe")]
    [InlineData("C:\\Zorbix\\zorbix.exe /silent", "C:\\Zorbix\\zorbix.exe")]
    [InlineData("C:\\Program Files\\Zorbix\\zorbix.exe", null)]
    [InlineData("C:\\Zorbix\\zorbix.exe C:\\Other\\other.exe", null)]
    [InlineData("\"C:\\Zorbix\\zorbix.exe\"x", null)]
    [InlineData("\"C:\\Zorbix\\zorbix.dll\"", null)]
    [InlineData("zorbix.exe", null)]
    [InlineData("\"%APPDATA%\\zorbix.exe\"", null)]
    public void StrictCommand_OneUnambiguousAbsoluteExecutable(string command, string? expected)
    {
        using var world = new ScanWorld();

        var path = StartupLocations.ExecutableOf(RegistryValue.String(command), world.Anchors.Normalizer);

        Assert.Equal(expected?.ToUpperInvariant(), path?.Value.ToUpperInvariant());
    }

    [Fact]
    public async Task S06_HostProgramOwnExeWithAnotherInstalledProgramsFilesInArguments_IsAConflictNotAFind()
    {
        using var world = NewWorld("java", "Java", @"C:\Program Files\Java", @"C:\Program Files\Java\bin\javaw.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\OtherApp\other.exe").AddFile(@"C:\Program Files\OtherApp\app.jar");
        world.Anchors.Add("other", "OtherApp", @"C:\Program Files\OtherApp", icon: @"C:\Program Files\OtherApp\other.exe");
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Cu, V64, Run, "OtherApp", RegistryValue.String("\"C:\\Program Files\\Java\\bin\\javaw.exe\" -jar \"C:\\Program Files\\OtherApp\\app.jar\""))
            .AddValue(Cu, V64, Run, "Own", RegistryValue.String("\"C:\\Program Files\\Java\\bin\\javaw.exe\" -jar \"C:\\Program Files\\Java\\own.jar\""));

        var result = await world.ScanAsync(await world.CaptureAsync("java"), Provider(world));

        Assert.Equal(Expect($@"{Cu}\{Run}|Own"), Rows(result));
        var skipped = Assert.Single(ScanWorld.All(result), f => f.Group == FindingGroup.Skipped);
        Assert.Equal("other", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public void ExpandString_QuotedKnownVariable_Found_UnknownVariable_Not_UnquotedWithSpaceAfterExpansion_Not()
    {
        using var world = new ScanWorld();
        var n = world.Anchors.Normalizer;

        Assert.NotNull(StartupLocations.ExecutableOf(RegistryValue.ExpandString("\"%ProgramFiles%\\Zorbix\\zorbix.exe\" /x"), n));
        Assert.Null(StartupLocations.ExecutableOf(RegistryValue.ExpandString("\"%UNKNOWN%\\zorbix.exe\""), n));
        Assert.Null(StartupLocations.ExecutableOf(RegistryValue.ExpandString("%ProgramFiles%\\Zorbix\\zorbix.exe /x"), n));
    }
}
