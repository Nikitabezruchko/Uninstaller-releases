using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-031 through the scanner on fakes (S-17): App Paths, SharedDLLs, MuiCache and Compatibility Assistant values. "Foo" of the spec is "Zorbix".</summary>
public sealed class SharedRegistryValueProviderTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryView V64 = RegistryView.Registry64;
    private const RegistryView V32 = RegistryView.Registry32;
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    private const string SharedDlls = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
    private const string Mui = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static SharedRegistryValueProvider Provider(ScanWorld world, IRegistry? registry = null) =>
        new(registry ?? world.Anchors.System.Registry, world.Anchors.System.FileSystem, world.Anchors.System.Environment,
            world.Anchors.Normalizer, new RegistryValuePathReader(world.Anchors.Normalizer),
            new ListLogger<SharedRegistryValueProvider>());

    private static List<string> Expect(params string[] items) => [.. items.Select(i => i.ToUpperInvariant()).Order(StringComparer.Ordinal)];

    private static List<string> Values(ScanResult result, FindingGroup group = FindingGroup.Registry) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => f.Target).OfType<RegistryValueTarget>()
            .Select(v => $@"{v.Key.Hive}\{v.Key.PhysicalSubKey}|{v.ValueName}".ToUpperInvariant()).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Layers_ListsOnlyLiteralMissingOwnedExeStrings_OncePerPhysicalValue()
    {
        using var world = NewWorld();
        const string layers = SharedRegistryLocations.CompatibilityLayersContainer;
        const string missing = Root + @"\gone.exe";
        const string denied = Root + @"\denied.exe";
        world.Anchors.Files.AddFile(denied).DenyAccess(denied);
        var registry = world.Anchors.System.Registry;
        foreach (var name in new[] { missing, Exe, denied, Root + @"2\zorbix.exe", @"%ProgramFiles%\Zorbix\gone.exe", Root + @"\gone.txt" })
        {
            registry.AddValue(Cu, V64, layers, name, RegistryValue.String("~ WIN7RTM"));
        }

        registry.AddValue(Cu, V32, layers, missing, RegistryValue.String("~ WIN7RTM"))
            .AddValue(Cu, V64, layers, Root + @"\binary.exe", RegistryValue.Binary([1]))
            .AddValue(Cu, V64, layers + @"\Sub", missing, RegistryValue.String("~ WIN7RTM"))
            .AddValue(Lm, V64, layers, missing, RegistryValue.String("~ WIN7RTM"))
            .AddValue(Lm, V32, layers, missing, RegistryValue.String("~ WIN7RTM"));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        var machine32 = RegistryViewMapping.ToPhysical(Lm, V32, layers);
        Assert.Equal(Expect([$@"{Cu}\{layers}|{missing}", .. new[] { layers, machine32 }
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => $@"{Lm}\{path}|{missing}")]), Values(result));
        Assert.All(result.Findings, f => Assert.Equal(Confidence.High, f.Confidence));
    }

    [Fact]
    public async Task AC01_OwnAppPaths32_ForeignAppPaths64_MixedPath_OwnMuiCache_OnlyDefaultValueAndCache()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Program Files\Other\other.exe");
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V32, $@"{AppPaths}\zorbix.exe", "", RegistryValue.String(Exe))
            .AddValue(Lm, V32, $@"{AppPaths}\zorbix.exe", "Path", RegistryValue.String($@"{Root};C:\Program Files\Other"))
            .AddValue(Lm, V64, $@"{AppPaths}\other.exe", "", RegistryValue.String(@"C:\Program Files\Other\other.exe"))
            .AddValue(Cu, V64, Mui, Exe + ".FriendlyAppName", RegistryValue.String("Zorbix Viewer"))
            .AddValue(Cu, V64, Mui, @"C:\Program Files\Other\other.exe.FriendlyAppName", RegistryValue.String("Other"))
            .AddValue(Cu, V64, Mui, @"C:\Program Files\Other\other.exe.Zorbix", RegistryValue.String("text says Zorbix"));
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, Provider(world));

        Assert.Equal(Expect(
            // The 32-bit App Paths of the world is the shared (System link) key: the same physical entry, listed once.
            $@"{Lm}\{AppPaths}\zorbix.exe|",
            $@"{Cu}\{Mui}|{Exe}.FriendlyAppName"),
            Values(result));
        Assert.All(result.Findings, f => Assert.Equal(Confidence.High, f.Confidence));
    }

    [Fact]
    public async Task P106_CompatibilityStore_OnlyOwnExeAndExeInsideTheRoot_HkcuOnly()
    {
        const string store = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\bin\helper.exe");
        var registry = world.Anchors.System.Registry;
        foreach (var name in new[]
        {
            Exe, Root + @"\bin\helper.exe", Root + @"2\zorbix.exe", @"C:\Program Files\Other\zorbix.exe", Root + @"\notes.txt",
            "SIGN.MEDIA=1A2B zorbix.exe", @"%ProgramFiles%\Zorbix\zorbix.exe",
        })
        {
            registry.AddValue(Cu, V64, store, name, RegistryValue.Binary([1, 2]));
        }

        registry.AddValue(Cu, V64, store + @"\Sub", Exe, RegistryValue.Binary([1])).AddValue(Lm, V64, store, Exe, RegistryValue.Binary([1]));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect($@"{Cu}\{store}|{Exe}", $@"{Cu}\{store}|{Root}\bin\helper.exe"), Values(result));
        Assert.All(result.Findings, f => Assert.Equal(Confidence.High, f.Confidence));
    }

    [Fact]
    public async Task AC01_PathInsideRoot_FoundBesideTheExe_NeverWithoutIt()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V64, $@"{AppPaths}\zorbix.exe", "", RegistryValue.String($"\"{Exe}\""))
            .AddValue(Lm, V64, $@"{AppPaths}\zorbix.exe", "Path", RegistryValue.String($@"{Root};{Root}\bin\"))
            .AddValue(Lm, V64, $@"{AppPaths}\viewer.exe", "", RegistryValue.String(@"C:\Elsewhere\viewer.exe"))
            .AddValue(Lm, V64, $@"{AppPaths}\viewer.exe", "Path", RegistryValue.String(Root));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect(
            $@"{Lm}\{AppPaths}\zorbix.exe|", $@"{Lm}\{AppPaths}\zorbix.exe|Path"),
            Values(result));
        Assert.DoesNotContain(result.Findings, f => f.Target is RegistryKeyTarget);
    }

    [Fact]
    public async Task AC02_SharedDlls_OnlyASingleOwnRegistrationWithCounterOne()
    {
        using var world = NewWorld();
        foreach (var name in new[] { "one", "two", "text", "twice", "mine" })
        {
            world.Anchors.Files.AddFile($@"{Root}\{name}.dll");
        }

        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V64, SharedDlls, $@"{Root}\one.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, $@"{Root}\two.dll", RegistryValue.DWord(2))
            .AddValue(Lm, V64, SharedDlls, $@"{Root}\text.dll", RegistryValue.String("1"))
            .AddValue(Lm, V64, SharedDlls, $@"{Root}\twice.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V32, SharedDlls, $@"{Root}\twice.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Other\foreign.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, $@"{Root}\mine.dll", RegistryValue.DWord(1))
            // A Windows Installer product (not ours) lists the file as its component: not a single own registration.
            .AddValue(Lm, V64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Components\0A1B2C3D4E5F60718293A4B5C6D7E8F9",
                "0A1B2C3D4E5F60718293A4B5C6D7E8F9", RegistryValue.String($@"{Root}\mine.dll"));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world));

        Assert.Equal(Expect($@"{Lm}\{SharedDlls}|{Root}\one.dll"), Values(result));
    }

    /// <summary>The Windows Installer database is tens of thousands of keys: a counter of another program is no reason to read it.</summary>
    [Fact]
    public async Task ForeignCounters_DoNotReadTheInstallerDatabase()
    {
        using var world = NewWorld();
        world.Anchors.System.Registry.AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Other\foreign.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V32, SharedDlls, @"C:\Program Files\Other\foreign32.dll", RegistryValue.DWord(1));
        var recording = new RecordingRegistry(world.Anchors.System.Registry);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, recording));

        Assert.Empty(result.Findings);
        Assert.Equal(0, InstallerReads(recording));
    }

    /// <summary>The own counter needs the database, S-09 of the guard needs it for every file: one search reads it once.</summary>
    [Fact]
    public async Task OwnCounter_InstallerDatabaseIsReadOncePerSearch()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile($@"{Root}\own.dll");
        world.Anchors.System.Registry.AddValue(Lm, V64, SharedDlls, $@"{Root}\own.dll", RegistryValue.DWord(1));
        var recording = new RecordingRegistry(world.Anchors.System.Registry);
        world.GuardOverride = new SafetyGuard(world.Anchors.Normalizer, world.Anchors.System.Environment, world.Anchors.System.FileSystem,
            world.Anchors.System.Registry, world.Anchors.Settings,
            [new ForeignRootRule(), new SharedFileRule(recording, world.Anchors.Normalizer, new ListLogger<SharedFileRule>())], world.Anchors.GuardLog);
        var targets = await world.CaptureAsync("z");
        var file = new TestProvider("files", world.File($@"{Root}\own.dll", "z"));

        var result = await world.ScanAsync(targets, Provider(world, recording), file);

        Assert.Equal(Expect($@"{Lm}\{SharedDlls}|{Root}\own.dll"), Values(result));
        Assert.NotNull(ScanWorld.At(result, $@"{Root}\own.dll"));
        Assert.Equal(1, InstallerReads(recording));

        await world.ScanAsync(targets, Provider(world, recording), file);
        Assert.Equal(2, InstallerReads(recording)); // the next search reads afresh
    }

    private static int InstallerReads(RecordingRegistry registry) => registry.Calls.Count(c =>
        c.Operation == nameof(IRegistry.GetSubKeyNames) && c.SubKey.EndsWith(@"Installer\UserData", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task AC03_LinkContainersAndEntries_NotEnteredNotOffered()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        registry.AddKey(Lm, V64, $@"{AppPaths}\real.exe")
            .AddLink(Lm, V64, $@"{AppPaths}\zorbix.exe", @"\REGISTRY\MACHINE\SOFTWARE\Elsewhere")
            .AddLink(Cu, V64, Mui, @"\REGISTRY\MACHINE\SOFTWARE\Elsewhere")
            .AddValue(Lm, V64, @"SOFTWARE\Elsewhere", Exe + ".FriendlyAppName", RegistryValue.String("x"))
            .AddValue(Lm, V64, @"SOFTWARE\Elsewhere", "", RegistryValue.String(Exe));
        var recording = new Scanning.Providers.RecordingRegistry(registry);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, recording));

        Assert.Empty(result.Findings);
        Assert.DoesNotContain(recording.Calls, c =>
            (c.SubKey.EndsWith(@"zorbix.exe", StringComparison.OrdinalIgnoreCase) || c.SubKey.EndsWith("MuiCache", StringComparison.OrdinalIgnoreCase))
            && c.Operation != nameof(IRegistry.GetKeyInfo));
    }

    [Fact]
    public async Task AC04_FullViewerRoot_OwnFound_Viewer2UnknownVariableWindowsRelativeAndNeighbourDllNot()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\viewer2.exe").AddFile(@"C:\Windows\System32\notepad.exe")
            .AddFile(@"C:\Program Files\Viewer\v.dll");
        var registry = world.Anchors.System.Registry;
        foreach (var path in new[]
        {
            @"C:\Program Files\Viewer\viewer.exe", @"C:\Program Files\Viewer2\viewer2.exe", @"%UNKNOWN%\viewer.exe",
            @"C:\Windows\System32\notepad.exe", @"relative\viewer.exe", @"C:\Program Files\Viewer2\..\Viewer2\x.exe",
        })
        {
            registry.AddValue(Cu, V64, Mui, path + ".FriendlyAppName", RegistryValue.String("x"));
        }

        registry.AddValue(Lm, V64, $@"{AppPaths}\viewer2.exe", "", RegistryValue.String(@"C:\Program Files\Viewer2\viewer2.exe"))
            .AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Viewer\v.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Viewer2\v.dll", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, @"C:\Windows\System32\notepad.exe", RegistryValue.DWord(1))
            .AddValue(Lm, V64, SharedDlls, @"%UNKNOWN%\v.dll", RegistryValue.DWord(1));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        // Positive control: the root is Full, so only the own exe and the own dll are found; every other name stops at the check.
        Assert.Equal(
            Expect($@"{Cu}\{Mui}|C:\Program Files\Viewer\viewer.exe.FriendlyAppName", $@"{Lm}\{SharedDlls}|C:\Program Files\Viewer\v.dll"),
            Values(result));
        Assert.Empty(Values(result, FindingGroup.Skipped));
    }

    [Fact]
    public async Task AC04_NestedForeignInstall_RootBecomesReduced_NothingIsOffered()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        world.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        world.Anchors.System.Registry.AddValue(Cu, V64, Mui, @"C:\Program Files\Viewer\plugins\inner\inner.exe.FriendlyAppName", RegistryValue.String("x"))
            .AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Viewer\plugins\inner\i.dll", RegistryValue.DWord(1));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(ScanWorld.All(result));
    }

    [Fact]
    public async Task AC04_S06_AnotherProgramSharesTheRoot_ConflictShownInSkippedNothingSelectable()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.System.Registry.AddValue(Lm, V64, $@"{AppPaths}\viewer.exe", "", RegistryValue.String(@"C:\Program Files\Viewer\viewer.exe"))
            .AddValue(Cu, V64, Mui, @"C:\Program Files\Viewer\viewer.exe.FriendlyAppName", RegistryValue.String("Viewer"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(Values(result));
        var skipped = ScanWorld.All(result).Where(f => f.Group == FindingGroup.Skipped).ToList();
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, f => Assert.Equal("bundle", Assert.Single(f.SkipReason!.Programs).Id.Value));
        Assert.All(ScanWorld.All(result), f => Assert.False(f.IsSelectable));
    }

    [Fact]
    public async Task AC04_FileSystemLinkInTheBoundPath_NotOffered()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Windows\System32\x.exe").AddFile(@"C:\Windows\System32\x.dll")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Windows\System32");
        world.Anchors.System.Registry.AddValue(Cu, V64, Mui, @"C:\Program Files\Viewer\lnk\x.exe.FriendlyAppName", RegistryValue.String("x"))
            .AddValue(Lm, V64, SharedDlls, @"C:\Program Files\Viewer\lnk\x.dll", RegistryValue.DWord(1));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(ScanWorld.All(result));
    }

    [Fact]
    public async Task AC05_UnreadableEntryBeforeOwn_OwnFoundThenCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V64, $@"{AppPaths}\a.exe", "", RegistryValue.String(@"C:\Program Files\Zorbix\a.exe"))
            .DenyAccess(Lm, V64, $@"{AppPaths}\a.exe");
        registry.AddValue(Lm, V64, $@"{AppPaths}\zorbix.exe", "", RegistryValue.String(Exe));
        for (var i = 0; i < 300; i++)
        {
            registry.AddValue(Lm, V64, $@"{AppPaths}\app{i}.exe", "", RegistryValue.String($@"C:\Apps\app{i}.exe"));
        }

        var recording = new Scanning.Providers.RecordingRegistry(registry);
        var provider = Provider(world, recording);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(Expect($@"{Lm}\{AppPaths}\zorbix.exe|"), Values(result));
        Assert.All(recording.Calls, c => Assert.Contains(c.Operation, new[] { "GetKeyInfo", "GetSubKeyNames", "GetValueNames", "GetValue" }));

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
}
