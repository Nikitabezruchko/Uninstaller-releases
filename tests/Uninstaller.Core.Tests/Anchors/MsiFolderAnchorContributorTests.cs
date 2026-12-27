using Microsoft.Extensions.Time.Testing;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>BUG-027-01: an MSI program without InstallLocation and icon (Oracle VirtualBox 7.2.24; data of the real record).</summary>
public sealed class MsiFolderAnchorContributorTests
{
    private const string Code = "{474CA340-7D6A-41A7-B947-E8F2F040E24F}";
    private const string Packed = "043AC474A6D77A149B748E2F0F042EF4";
    private const string OtherPacked = "3E597EC01E2E4F940A72D8E7B1D16E62";
    private const string Folder = @"C:\Program Files\Oracle\VirtualBox";
    private const string Machine = "S-1-5-18";
    private readonly FakeTimeProvider _time = TestClock.Create();
    private int _component;

    private ScanWorld World(params string[] paths)
    {
        var w = new ScanWorld();
        AddMsi(w, "vbox", "Oracle VirtualBox 7.2.24", Code, "Oracle and/or its affiliates");
        foreach (var path in paths)
        {
            Component(w, path, Packed);
        }

        w.Anchors.Contributors.Add(new MsiFolderAnchorContributor(w.Anchors.System.Registry, w.Anchors.System.Environment, w.Anchors.Normalizer,
            w.Anchors.Files, _time, new ListLogger<MsiFolderAnchorContributor>()));
        return w;
    }

    private static void AddMsi(ScanWorld w, string id, string name, string code, string publisher, string? location = null, string? icon = null) =>
        w.Anchors.Add(id, name, location, icon, $"MsiExec.exe /I{code}", publisher, d => d with { ProductCode = code, WindowsInstaller = true });

    private void Component(ScanWorld w, string path, params string[] products) => ComponentOf(Machine, w, path, products);

    private void ComponentOf(string sid, ScanWorld w, string path, params string[] products)
    {
        var key = $@"{MsiComponentPaths.Root}\{sid}\Components\{++_component:X32}";
        foreach (var product in products)
        {
            w.Anchors.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, product, RegistryValue.String(path));
        }
    }

    private static async Task<IReadOnlyList<string>> RootsAsync(ScanWorld w) => AnchorWorld.Roots((await w.CaptureAsync("vbox")).Primary);

    [Fact]
    public async Task TheFolderOfTheProduct_IsATrustedRoot()
    {
        using var w = World(@"21:\Software\Oracle\VirtualBox\Install\", Folder + @"\", Folder + @"\VBoxSDS.exe", Folder + @"\doc\UserManual.pdf");

        var targets = await w.CaptureAsync("vbox");
        var index = await w.Anchors.IndexAsync(targets);

        var (root, trust) = Assert.Single(index.GetTargetRoots(targets.Primary));
        Assert.Equal(Folder, root.Path.Value);
        Assert.Equal(RootTrust.Full, trust);
        Assert.Empty(targets.Primary.Anchors.Executables);
    }

    [Fact]
    public async Task APerUserProduct_IsFoundToo()
    {
        const string local = AnchorWorld.Local + @"\Programs\Oracle VirtualBox";
        using var w = World();
        ComponentOf("S-1-5-21-1-2-3-1001", w, local + @"\a.exe", Packed);

        Assert.Equal([local], await RootsAsync(w));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Oracle\VBox.exe")] // the publisher's folder
    [InlineData(@"C:\Program Files\Oracle\VirtualBox Extras\a.exe")] // one word of the name
    [InlineData(@"C:\Program Files\Common Files\Oracle\VirtualBox\a.dll")]
    [InlineData(@"C:\ProgramData\Oracle VirtualBox\a.dat")]
    [InlineData(AnchorWorld.Local + @"\Oracle VirtualBox\a.dat")]
    [InlineData(@"C:\Users\alice\Documents\Oracle VirtualBox\a.txt")]
    [InlineData(@"C:\Windows\Oracle VirtualBox\a.dll")]
    [InlineData(@"C?\Program Files\Oracle\VirtualBox\a.dll")] // shared by a counter
    [InlineData(@"C:\Program Files\Oracle\VirtualBox\")] // no file
    [InlineData(@"02:\SOFTWARE\Oracle\VirtualBox\a")]
    [InlineData(@"\\server\share\Oracle VirtualBox\a.exe")]
    public async Task S01_OtherFolders_AreNotRoots(string path)
    {
        using var w = World(path);

        Assert.Empty(await RootsAsync(w));
    }

    [Theory] // S3-2: outside the places for programs only the folder of an own exe
    [InlineData(@"D:\Oracle VirtualBox\7.2\vbox.exe", null)]
    [InlineData(@"D:\Oracle VirtualBox\readme.txt", null)]
    [InlineData(@"D:\Oracle VirtualBox\Oracle VirtualBox\vbox.exe", @"D:\Oracle VirtualBox\Oracle VirtualBox")]
    [InlineData(@"D:\Apps\Oracle\VirtualBox\vbox.exe", @"D:\Apps\Oracle\VirtualBox")]
    [InlineData(@"C:\Program Files\Oracle VirtualBox\7.2\vbox.exe", @"C:\Program Files\Oracle VirtualBox")]
    public async Task S01_InAnUnusualPlace_OnlyTheFolderOfAnOwnExe(string path, string? root)
    {
        using var w = World(path);

        Assert.Equal(root is null ? [] : [root], await RootsAsync(w));
    }

    [Theory] // S3-1: the user moved the folder to another drive
    [InlineData(KnownFolder.Documents)]
    [InlineData(KnownFolder.Downloads)]
    [InlineData(KnownFolder.Desktop)]
    [InlineData(KnownFolder.OneDrive)]
    public async Task S03_AMovedPersonalFolder_IsNotARoot(KnownFolder personal)
    {
        using var w = World(@"D:\Mine\Oracle VirtualBox\sample.exe", @"D:\Mine\Oracle VirtualBox\sample.txt");
        w.Anchors.System.Environment.SetKnownFolder(personal, @"D:\Mine");

        Assert.Empty(await RootsAsync(w));
    }

    [Fact]
    public async Task TheSameSnapshot_IsReadAgainAfterAMinute()
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        var snapshot = w.Anchors.Snapshot();
        var program = snapshot.Programs.Single();
        var contributor = w.Anchors.Contributors.Single();
        Assert.Single(contributor.ContributeToTarget(program, snapshot).Roots);

        Component(w, Folder + @"\other.dll", OtherPacked);
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Empty(contributor.ContributeToTarget(program, snapshot).Roots);
    }

    [Theory] // S-05, S-06: another product, even one missing from the list of programs
    [InlineData(Folder + @"\plugins\other.dll")]
    [InlineData(@"C?\Program Files\Oracle\VirtualBox\other.dll")]
    [InlineData(@"C:\?Program Files\Oracle\VirtualBox\other.dll")]
    [InlineData(@"c:\program files\oracle\virtualbox\")]
    [InlineData(@"C:\Program Files\\Oracle\VirtualBox\other.dll")]
    public async Task S05_AFolderWithFilesOfAnotherProduct_IsNotARoot(string other)
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        Component(w, other, OtherPacked);

        Assert.Empty(await RootsAsync(w));
    }

    [Fact]
    public async Task S09_AComponentOfTwoProducts_ProvesNothing()
    {
        using var w = World();
        Component(w, Folder + @"\VBoxSDS.exe", Packed, OtherPacked);

        Assert.Empty(await RootsAsync(w));
    }

    [Fact]
    public async Task ANeighbourWithASimilarName_DoesNotDisturb()
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        Component(w, Folder + @" Tools\x.exe", OtherPacked);

        Assert.Equal([Folder], await RootsAsync(w));
    }

    [Fact]
    public async Task AnUnreadableComponent_GivesNoRoot()
    {
        using var w = World(Folder + @"\VBoxSDS.exe", Folder + @"\VBoxWebSrv.exe");
        w.Anchors.System.Registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{MsiComponentPaths.Root}\{Machine}\Components\{2:X32}");

        Assert.Empty(await RootsAsync(w));
    }

    [Fact]
    public async Task AProgramWithItsOwnFolder_IsLeftAlone()
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        AddMsi(w, "vbox", "Oracle VirtualBox 7.2.24", Code, "Oracle", @"D:\VBox");

        Assert.Equal([@"D:\VBox"], await RootsAsync(w));
    }

    [Fact]
    public async Task ANewSnapshot_IsReadAgain()
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        Assert.Equal([Folder], await RootsAsync(w));

        Component(w, Folder + @"\other.dll", OtherPacked);

        Assert.Empty(await RootsAsync(w));
    }

    [Theory]
    [InlineData(".VirtualBox", null, true)]
    [InlineData(".Oracle", null, false)]
    [InlineData(".VirtualBoxes", null, false)]
    [InlineData(".VirtualBox", "VirtualBox", false)] // S-06: another program is named so
    [InlineData(".VirtualBox", "Zorbix", false)] // or lives in a folder named so
    public async Task TheSettingsFolderOfTheProfile_IsShownButNotSelected(string folder, string? other, bool offered)
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        w.Anchors.Files.AddFile(Folder + @"\VBoxSVC.exe").AddFile($@"C:\Users\alice\{folder}\VirtualBox.xml");
        if (other is not null)
        {
            w.Anchors.Add("o", other, @"D:\Apps\VirtualBox");
            w.Anchors.Files.AddDirectory(@"D:\Apps\VirtualBox");
        }

        var targets = await w.CaptureAsync("vbox");
        w.Anchors.Files.RemoveByAnotherProcess(Folder);
        w.Anchors.Remove("vbox");
        var found = ScanWorld.At(await w.LeftoversAsync(targets), $@"C:\Users\alice\{folder}");

        Assert.Equal(offered, found?.IsSelectable ?? false);
        Assert.False(found?.IsSelectedByDefault ?? false);
        if (offered)
        {
            Assert.Equal(Confidence.Low, found!.Confidence);
        }
    }

    [Fact]
    public async Task WhatStaysInTheFolder_IsFound()
    {
        using var w = World(Folder + @"\VBoxSDS.exe");
        w.Anchors.Files.AddFile(Folder + @"\log.txt");

        var found = ScanWorld.At(await w.LeftoversAsync(await w.CaptureAsync("vbox")), Folder);

        Assert.True(found!.IsSelectedByDefault);
    }
}
