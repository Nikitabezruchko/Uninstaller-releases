using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning.Providers;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>BUG-029-02, S-10: a folder or a key found by a part of the program name may belong to its neighbours too (the real layout of
/// Logi Options+ next to Logitech G HUB).</summary>
public sealed class PartialNameSharedFolderTests
{
    private const string Local = @"C:\Users\alice\AppData\Local";

    private static ScanWorld World(string? ghubPublisher = "Logitech")
    {
        var world = new ScanWorld();
        world.Anchors.Add("options", "Logi Options+", publisher: "Logitech");
        if (ghubPublisher is not null)
        {
            world.Anchors.Add("ghub", "Logitech G HUB", @"C:\Program Files\LGHUB", publisher: ghubPublisher);
        }

        world.Anchors.Files
            .AddFile(@"C:\Program Files\Logi\Trueforce\1_3_12\trueforce_sdk_x64.dll")
            .AddFile(@"C:\Program Files\Logi\wheel_sdk\9_1_1\logi_steering_wheel_x64.dll")
            .AddFile(@"C:\ProgramData\Logi\GHUB\Logs\hub.log")
            .AddFile(@"C:\ProgramData\Logi\LogiOptionsPlus\Logs\options.log")
            .AddFile($@"{Local}\Logi\LogiPluginService\Logs\plugin.log")
            .AddFile($@"{Local}\Temp\com.logi.optionsplus.agent.logs\1.log")
            .AddFile($@"{Local}\Temp\com.logi.ghub.logs\1.log");
        return world;
    }

    [Fact]
    public async Task SiblingOfTheSamePublisher_SharedFoldersAreNotOffered_OwnOnesAre()
    {
        using var world = World();

        var result = await world.LeftoversAsync(await world.CaptureAsync("options"));

        Assert.Null(ScanWorld.At(result, @"C:\Program Files\Logi"));
        Assert.Null(ScanWorld.At(result, $@"{Local}\Logi"));
        Assert.Null(ScanWorld.At(result, $@"{Local}\Temp\com.logi.ghub.logs"));
        Assert.Equal(ContentMode.IfEmpty, ScanWorld.At(result, @"C:\ProgramData\Logi")!.Contents!.Mode);
        Assert.Null(ScanWorld.At(result, @"C:\ProgramData\Logi\GHUB"));
        Assert.NotEqual(ContentMode.IfEmpty, ScanWorld.At(result, @"C:\ProgramData\Logi\LogiOptionsPlus")!.Contents!.Mode);
        Assert.Equal(Confidence.Low, ScanWorld.At(result, $@"{Local}\Temp\com.logi.optionsplus.agent.logs")!.Confidence);
    }

    /// <summary>No related program at all: what lies inside is enough.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\ProgramData\Logi\Zorbix")] // its root is hidden from the listing (S16-2)
    [InlineData(@"C:\ProgramData\Logi\deep\zrb")]
    public async Task NeighbourInside_IsNotTaken(string? installedAt)
    {
        using var world = World(ghubPublisher: null);
        world.Anchors.Add("other", "Zorbix", installedAt, publisher: "Acme");
        world.Anchors.Files.AddFile($@"{installedAt ?? @"C:\ProgramData\Logi\Zorbix"}\data.bin").AddFile(@"C:\ProgramData\Logi\wheel_sdk\wheel.dll");

        var result = await world.LeftoversAsync(await world.CaptureAsync("options"));

        AssertNotTaken(result, @"C:\ProgramData\Logi");
        Assert.Null(ScanWorld.At(result, @"C:\ProgramData\Logi\Zorbix"));
    }

    /// <summary>S16-5: publishers written differently, short or missing.</summary>
    [Theory]
    [InlineData("Logi Options+", "Logitech", "Logitech G HUB", "", "Logi")]
    [InlineData("Logi Options+", "", "Logitech G HUB", "Logitech", "Logi")]
    [InlineData("Logi Options+", "Logi", "G HUB", "Logitech Europe S.A.", "Logi")]
    [InlineData("HP Connection Optimizer", "HP Inc.", "Zorbix", "HP Development Company, L.P.", "Connection")]
    [InlineData("Logi Go", "Logitech", "Logitech G HUB", "Logitech", "Logi Goals")] // S16-6
    [InlineData("Logi G", "", "Logitech G HUB", "", "Logi")]
    public async Task RelatedPrograms_PartialNameIsNotTaken(string name, string publisher, string other, string otherPublisher, string folder)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("own", name, publisher: publisher);
        world.Anchors.Add("other", other, publisher: otherPublisher);
        world.Anchors.Files.AddFile($@"C:\ProgramData\{folder}\data\1.bin");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("own")), $@"C:\ProgramData\{folder}");
    }

    /// <summary>S16-1: the inside of a neighbour's folder / key is the neighbour's, whatever its name.</summary>
    [Fact]
    public async Task InsideOfANeighboursFolder_IsNeverSelectable()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("viewer", "Acme Viewer", publisher: "Acme");
        world.Anchors.Add("suite", "Acme Suite", publisher: "Acme");
        world.Anchors.Files.AddFile(@"C:\ProgramData\Acme Suite\Viewer\1.bin");
        world.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Acme Suite\Viewer");

        var result = await world.LeftoversAsync(await world.CaptureAsync("viewer"));

        Assert.All(ScanWorld.All(result), f => Assert.NotNull(f.SkipReason));
    }

    /// <summary>S16-3: a shared folder recorded as the install location does not free the folders inside from the rule.</summary>
    [Fact]
    public async Task InsideOfASharedRoot_PartialNameIsNotTaken()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("own", "Zorbix Photo Editor", @"C:\Program Files\Acme", icon: @"C:\Program Files\Acme\Editor\e.exe", publisher: "Acme");
        world.Anchors.Add("other", "Acme Suite", publisher: "Acme");
        world.Anchors.Files.AddFile(@"C:\Program Files\Acme\Editor\e.exe").AddFile(@"C:\Program Files\Acme\Photo Library\1.jpg");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("own")), @"C:\Program Files\Acme\Photo Library");
    }

    /// <summary>S-06: a folder that would stay because of its neighbours is marked, an own one is not.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(@"C:\ProgramData\Acme\Other\1.bin", true)]
    [InlineData(@"C:\ProgramData\Acme\readme.txt", true)]
    public async Task PublisherFolder_IsMarkedWhenItWouldStay(string? neighbour, bool stays)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("own", "Acme Viewer", publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(@"C:\ProgramData\Acme\Viewer\1.bin");
        if (neighbour is not null)
        {
            world.Anchors.Files.AddFile(neighbour);
        }

        world.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Acme\Viewer");
        if (neighbour is not null)
        {
            world.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Acme\Other");
        }

        var result = await world.LeftoversAsync(await world.CaptureAsync("own"));
        var scan = new Core.Uninstall.WorkflowScan(result);

        foreach (var name in new[] { @"C:\ProgramData\Acme", @"HKCU\Software\Acme" })
        {
            var folder = ScanWorld.At(result, name)!;
            Assert.Equal(stays, folder.Contents!.KeepsOthers);
            Assert.Equal(!stays, scan.Shown.Contains(scan.IdOf(folder)));
            Assert.Equal(!stays, scan.DefaultSelection.Contains(scan.IdOf(folder)));
            Assert.Contains(scan.IdOf(Assert.Single(folder.Children)), scan.Shown);
        }
    }

    /// <summary>One word of the name inside a shared folder may be the neighbour's.</summary>
    [Fact]
    public async Task InsideASharedFolder_OnlyTheFullNameCounts()
    {
        using var world = World();
        world.Anchors.Files.AddFile(@"C:\ProgramData\Logi G HUB\Options\1.bin").AddFile(@"C:\ProgramData\Logi\Options\1.bin");
        world.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Logi G HUB\Options");

        var result = await world.LeftoversAsync(await world.CaptureAsync("options"));

        Assert.Null(ScanWorld.At(result, @"C:\ProgramData\Logi G HUB\Options"));
        Assert.Null(ScanWorld.At(result, @"C:\ProgramData\Logi\Options"));
        Assert.Null(ScanWorld.At(result, @"HKCU\Software\Logi G HUB\Options"));
        Assert.NotNull(ScanWorld.At(result, @"C:\ProgramData\Logi\LogiOptionsPlus"));
    }

    /// <summary>S16-4: "cannot be read" is not "empty".</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UnreadableContents_AreShared(bool unreadable, bool expected)
    {
        using var world = World(ghubPublisher: null);
        var targets = await world.CaptureAsync("options");
        var rule = new PartialNameRule(await world.Anchors.IndexAsync(targets));
        var found = targets.Primary.Anchors.Name.Assess("Logi", NameSubject.RegistryKey, isStandardLocation: true)!.Value;

        Assert.Equal(expected, rule.MayBeShared(targets.Primary, found, "Logi", folder: null, () => unreadable ? null : []));
    }

    private static void AssertNotTaken(Core.Scanning.ScanResult result, string folder)
    {
        var found = ScanWorld.At(result, folder);
        Assert.True(found is null || found.SkipReason is not null || found.Contents?.Mode == ContentMode.IfEmpty,
            $"{folder}: {found?.Confidence}, mode={found?.Contents?.Mode}");
    }

    [Fact]
    public async Task NoOtherProgram_FolderIsOfferedAsBefore_NotTicked()
    {
        using var world = World(ghubPublisher: null);

        var found = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("options")), $@"{Local}\Logi");

        Assert.Equal((Confidence.Low, false, ContentMode.ElementWise), (found!.Confidence, found.IsSelectedByDefault, found.Contents!.Mode));
    }

    [Fact]
    public async Task Registry_SharedKeyIsNotOffered_OwnKeysAre()
    {
        using var world = World();
        var user = RegistryHive.CurrentUser;
        var view = RegistryView.Registry64;
        foreach (var key in new[] { @"Software\Logi\GHUB", @"Software\Logi\LogiOptionsPlus", @"Software\Logitech\LGHUB", @"Software\Logitech\LogiOptionsPlus" })
        {
            world.Anchors.System.Registry.AddKey(user, view, key);
        }

        var result = await world.LeftoversAsync(await world.CaptureAsync("options"));

        Assert.Equal(ContentMode.IfEmpty, ScanWorld.At(result, @"HKCU\Software\Logi")!.Contents!.Mode);
        Assert.Null(ScanWorld.At(result, @"HKCU\Software\Logi\GHUB"));
        Assert.Null(ScanWorld.At(result, @"HKCU\Software\Logitech\LGHUB"));
        Assert.NotNull(ScanWorld.At(result, @"HKCU\Software\Logi\LogiOptionsPlus"));
        Assert.NotNull(ScanWorld.At(result, @"HKCU\Software\Logitech\LogiOptionsPlus"));
    }
}
