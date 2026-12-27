using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>
/// S-05, S-10, F-027 FR-8: a program whose recorded folder is really a shared one ("D:\Games", a vendor folder). The neighbours are NOT in
/// the catalog (portable games, unpacked tools, own files), so only the trust of the root protects them.
/// </summary>
public sealed class WideInstallRootTests
{
    [Theory]
    [InlineData(@"D:\Games", @"D:\Games\Zorbix\Zorbix.exe", @"D:\Games\Portable Game\save.dat")]
    [InlineData(@"D:\Stuff", @"D:\Stuff\zrb\zrb.exe", @"D:\Stuff\Photos\1.jpg")]
    [InlineData(@"C:\Program Files\Acme", @"C:\Program Files\Acme\Zorbix\Zorbix.exe", @"C:\Program Files\Acme\Other\other.exe")]
    [InlineData(@"D:\Soft", @"D:\Soft\zorbix.exe", @"D:\Soft\Other Tool\tool.exe")]
    [InlineData(@"D:\Программы", @"D:\Программы\zorbix.exe", @"D:\Программы\Другая\tool.exe")]
    public async Task SharedFolderAsInstallLocation_NeighboursAreNotTaken(string location, string exe, string neighbour)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", location, icon: exe, publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(exe).AddFile(neighbour);

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        AssertNotTaken(result, location);
    }

    [Fact]
    public async Task VendorFolder_NamedByThePublisherWordOfTheProgramName_NeighboursAreNotTaken()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Acme Viewer", @"C:\Program Files\Acme", publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(@"C:\Program Files\Acme\Viewer\viewer.exe").AddFile(@"C:\Program Files\Acme\Other\other.exe");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("z")), @"C:\Program Files\Acme");
    }

    /// <summary>A word of the program name found in the folder name is a Low evidence that covers: it must not give the contents back.</summary>
    [Fact]
    public async Task VendorFolder_AlsoFoundByAWordOfTheName_NeighboursAreNotTaken()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Acme Zorbix", @"C:\Program Files\Acme Suite", icon: @"C:\Program Files\Acme Suite\Zorbix\zorbix.exe", publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(@"C:\Program Files\Acme Suite\Zorbix\zorbix.exe").AddFile(@"C:\Program Files\Acme Suite\Other\other.exe");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("z")), @"C:\Program Files\Acme Suite");
    }

    /// <summary>A generic word of the program name ("Backup", "Portable") does not make the folder with that word its own.</summary>
    [Theory]
    [InlineData("Iperius Backup", "Enter Srl", @"D:\Backup")]
    [InlineData("Soft Organizer", "Chemtable", @"D:\Soft")]
    [InlineData("Zorbix Portable", "Acme Inc.", @"D:\Portable")]
    [InlineData("Zorbix Emulators", "Acme Inc.", @"D:\Emulators")]
    [InlineData("Zorbix Mods", "Acme Inc.", @"D:\Mods")]
    [InlineData("Acme Backup", "Acme", @"D:\Backup")]
    [InlineData("Acme Archive", "Acme", @"D:\Archive")]
    [InlineData("Мои проекты", "Acme Inc.", @"D:\Проекты")]
    public async Task SharedFolder_NamedByAGenericWordOfTheProgramName_NeighboursAreNotTaken(string name, string publisher, string folder)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", name, folder, icon: $@"{folder}\zrb.exe", publisher: publisher);
        world.Anchors.Files.AddFile($@"{folder}\zrb.exe").AddFile($@"{folder}\Photos\1.jpg");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("z")), folder);
    }

    /// <summary>Right below the volume root a folder with another name may hold anything; the exe alone does not tick it.</summary>
    [Theory]
    [InlineData(@"D:\Kit", @"D:\Kit\zrb.exe", null)]
    [InlineData(@"D:\Kit", @"D:\Kit\bin\zrb.exe", null)]
    [InlineData(null, null, @"D:\Kit\unins000.exe")]
    public async Task UnrelatedFolderInTheVolumeRoot_IsFoundButNotTicked(string? location, string? exe, string? uninstaller)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", location, icon: exe, uninstall: uninstaller is null ? null : $"\"{uninstaller}\"", publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(exe ?? uninstaller!).AddFile(@"D:\Kit\Photos\1.jpg");

        var found = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("z")), @"D:\Kit");

        Assert.Equal((Confidence.Low, false), (found!.Confidence, found.IsSelectedByDefault));
    }

    [Theory]
    [InlineData(@"D:\Tools\unins000.exe", @"D:\Tools")]
    [InlineData(@"D:\Игры\uninstall.exe", @"D:\Игры")]
    public async Task SharedFolderOfABareUninstaller_NeighboursAreNotTaken(string uninstaller, string folder)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", uninstall: $"\"{uninstaller}\"");
        world.Anchors.Files.AddFile(uninstaller).AddFile($@"{folder}\Other Tool\tool.exe");

        AssertNotTaken(await world.LeftoversAsync(await world.CaptureAsync("z")), folder);
    }

    /// <summary>The folder of the program below the shared one, and a folder the exe itself confirms, are found as before.</summary>
    [Theory]
    [InlineData(@"D:\Games", @"D:\Games\Zorbix\Zorbix.exe", @"D:\Games\Zorbix")]
    [InlineData(@"D:\Zorbix", @"D:\Zorbix\a\zrb.exe", @"D:\Zorbix")]
    [InlineData(@"D:\Work\Kit", @"D:\Work\Kit\zrb.exe", @"D:\Work\Kit")]
    [InlineData(@"D:\Work\Kit", @"D:\Work\Kit\bin\zrb.exe", @"D:\Work\Kit")]
    [InlineData(@"C:\Program Files\Kit", @"C:\Program Files\Kit\zrb.exe", @"C:\Program Files\Kit")]
    [InlineData(@"C:\Program Files\Acme\Tools", @"C:\Program Files\Acme\Tools\zrb.exe", @"C:\Program Files\Acme\Tools")]
    [InlineData(@"D:\Games\Zorbix", @"D:\Games\Zorbix\a\b\zrb.exe", @"D:\Games\Zorbix")]
    public async Task OwnFolder_StillFoundWhole(string location, string exe, string expected)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", location, icon: exe, publisher: "Acme Inc.");
        world.Anchors.Files.AddFile(exe);

        var found = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("z")), expected);

        Assert.Equal((Confidence.High, true, ContentMode.Whole), (found!.Confidence, found.IsSelectedByDefault, found.Contents!.Mode));
    }

    /// <summary>Whatever ticks the row (the user, a tick on the whole group, the publisher's name) — it goes only when it is empty.</summary>
    private static void AssertNotTaken(Core.Scanning.ScanResult result, string folder)
    {
        var root = ScanWorld.At(result, folder);
        Assert.True(root is null || root.Contents?.Mode == ContentMode.IfEmpty,
            $"{folder}: {root?.Confidence}, selected={root?.IsSelectedByDefault}, mode={root?.Contents?.Mode}");
    }
}
