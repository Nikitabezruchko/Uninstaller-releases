using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-027 FR-8, FR-10..FR-14: owners by the deepest root, trust of target roots, rebuilds, contributors, packages.</summary>
public sealed class ForeignInstallIndexTests
{
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const string GameX = @"C:\Program Files (x86)\Steam\steamapps\common\Game X";

    [Fact]
    public async Task AC08_WideInstallLocation_SharedExecutableFolderFull_NamedFolderFull()
    {
        using var world = new AnchorWorld();
        world.Add("sr", "Super Racer", @"D:\Games", uninstall: "\"D:\\Uninstallers\\sr\\unins000.exe\"");

        var targets = await world.CaptureAsync("sr");
        var trust = (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).ToDictionary(r => r.Root.Path.Value, r => r.Trust);

        Assert.Equal(RootTrust.Shared, trust[@"D:\Games"]);
        Assert.Equal(RootTrust.Full, trust[@"D:\Uninstallers\sr"]);

        world.Add("sr", "Super Racer", @"D:\Games\Super Racer");
        targets = await world.CaptureAsync("sr");
        Assert.Equal(RootTrust.Full, (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).Single().Trust);
    }

    /// <summary>P-20 S2-1: a web address in the arguments (a feedback page) does not make the own uninstaller a launcher.</summary>
    [Fact]
    public async Task S05_UninstallerWithAWebAddressArgument_KeepsItsFolder()
    {
        using var world = new AnchorWorld();
        world.Add("z", "Zorbix", uninstall: "\"D:\\Zx\\remove.exe\" --survey=https://example.test/bye");

        var targets = await world.CaptureAsync("z");

        Assert.Equal([@"D:\Zx"], AnchorWorld.Roots(targets.Primary));
    }

    /// <summary>BUG-P20-02 / F-063 AC-11: the exe folder of a target without an install folder is fully trusted only when confirmed.</summary>
    [Theory]
    [InlineData("Foobar", "\"C:\\Launcher\\Launcher.exe\" --uninstall 5", @"C:\Launcher", RootTrust.Reduced)]
    [InlineData("Foobar", "\"D:\\Apps\\Uninst\\unins000.exe\"", @"D:\Apps\Uninst", RootTrust.Full)]
    [InlineData("Foobar", "\"D:\\Uninst\\unins000.exe\"", @"D:\Uninst", RootTrust.Reduced)] // S-10: an unrelated folder right below the volume root
    [InlineData("Foobar", "\"D:\\Foobar\\Foobar.exe\" /remove", @"D:\Foobar", RootTrust.Full)]
    [InlineData("Foobar", "\"D:\\Other\\x.exe\" /remove", @"D:\Other", RootTrust.Shared)]
    [InlineData("Foobar", "\"D:\\Zed\\x.exe\" /remove", @"D:\Zed", RootTrust.Reduced)]
    public async Task BugP20_02_ExecutableFolderWithoutInstallFolder_TrustNeedsConfirmation(string name, string uninstall, string folder, RootTrust expected)
    {
        using var world = new AnchorWorld();
        world.Add("g", name, uninstall: uninstall);

        var targets = await world.CaptureAsync("g");
        var trust = (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).Where(r => r.Root.Path.Value == folder).Select(r => r.Trust).ToList();

        Assert.Equal([expected], trust);
    }

    [Fact]
    public async Task AC09_VendorFolderWithForeignProductInside_ContainerUntilTheProductIsGone()
    {
        using var world = new AnchorWorld();
        world.Add("tool", "Acme Tool", @"C:\Program Files\Acme");
        world.Add("studio", "Acme Studio", @"C:\Program Files\Acme\Studio");
        var targets = await world.CaptureAsync("tool");

        Assert.Equal(RootTrust.Reduced, (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).Single().Trust);

        world.Remove("studio");
        Assert.Equal(RootTrust.Full, (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).Single().Trust);
    }

    [Fact]
    public async Task AC10_DeepestRootOwnsThePath()
    {
        using var world = new AnchorWorld();
        world.Add("discord", "Discord", $@"{AnchorWorld.Local}\Discord");
        world.Add("steam", "Steam", Steam);
        world.Add("gamex", "Game X", GameX);

        var index = await world.IndexAsync(await world.CaptureAsync("discord"));

        var owners = index.GetOwners(world.Path($@"{GameX}\discord-rpc.dll"));
        Assert.Equal(["gamex"], AnchorWorld.Ids(owners.Programs));
        Assert.Equal(GameX, owners.Root!.Value);
        Assert.Equal(["gamex"], AnchorWorld.Ids(index.GetProgramsWithRootsBelow(world.Path(Steam))));
    }

    [Theory]
    [InlineData(@"C:\Games\FooBar\a.dll", false)]
    [InlineData(@"C:\GAMES\foo\b.dll", true)]
    [InlineData(@"C:\Games\Foo\", true)]
    public async Task AC11_OwnerBySegmentBoundaryIgnoringCaseAndTrailingSlash(string path, bool ownedByFoo)
    {
        using var world = new AnchorWorld();
        world.Add("target", "Target App");
        world.Add("foo", "Foo", @"C:\Games\Foo");

        var index = await world.IndexAsync(await world.CaptureAsync("target"));

        var owners = index.GetOwners(world.Normalizer.Normalize(path, Core.Paths.PathInputKind.Text).Value!);
        Assert.Equal(ownedByFoo ? ["foo"] : [], AnchorWorld.Ids(owners.Programs));
    }

    [Fact]
    public async Task AC16_TwoProgramsWithOneFolder_BothOwners()
    {
        using var world = new AnchorWorld();
        world.Add("a", "Alpha", @"C:\Program Files\Shared");
        world.Add("b", "Bravo", @"C:\Program Files\Shared");

        var index = await world.IndexAsync(await world.CaptureAsync("a"));

        var owners = index.GetOwners(world.Path(@"C:\Program Files\Shared\x.dll"));
        Assert.Equal(["a", "b"], AnchorWorld.Ids(owners.Programs).Order());
        Assert.True(owners.HasTarget);
        Assert.True(owners.HasForeign);
    }

    [Fact]
    public async Task AC19_AnchorsAreFrozen_RecordAndFolderGoneAfterCapture()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Program Files\Foo\foo.exe");
        world.Add("foo", "Foo", @"C:\Program Files\Foo", "C:\\Program Files\\Foo\\foo.exe", configure: d => d with { ProductCode = "{11111111-2222-3333-4444-555555555555}" },
            keys: [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\foo"]);
        world.Add("other", "Other");
        var targets = await world.CaptureAsync("foo");
        var before = targets.Primary.Anchors;

        world.Remove("foo");
        world.Version = 2;
        var index = await world.IndexAsync(targets);

        Assert.Same(targets, index.Targets);
        Assert.Same(before, targets.Primary.Anchors);
        Assert.Equal([@"C:\Program Files\Foo"], AnchorWorld.Roots(targets.Primary));
        Assert.Single(before.Executables);
        Assert.Single(before.ProductCodes);
        Assert.Single(before.UninstallKeys);
        Assert.Equal(2, index.CatalogVersion);
        Assert.True(index.GetOwners(world.Path(@"C:\Program Files\Foo\x.dll")).HasTarget);
    }

    [Fact]
    public async Task AC21_Contributors_ExtraAnchorAndForeignRootAddedFailureDroppedProtectedRootRefused()
    {
        using var world = new AnchorWorld();
        world.Contributors.Add(new Contributor("appid", new TargetContribution([new ExtraAnchor("SteamAppId", "480")], [@"C:\Program Files"]))
        {
            Foreign = [new ForeignRootContribution(new ProgramId("steam"), @"D:\SteamLibrary"), new ForeignRootContribution(new ProgramId("gone"), @"D:\Gone")],
        });
        world.Contributors.Add(new Contributor("broken", null));
        world.Add("game", "Space War", @"C:\Games\Space War");
        world.Add("steam", "Steam", Steam);

        var targets = await world.CaptureAsync("game");
        var index = await world.IndexAsync(targets);

        var anchors = targets.Primary.Anchors;
        Assert.Equal([new ExtraAnchor("SteamAppId", "480")], anchors.Extra);
        Assert.Equal([@"C:\Games\Space War"], AnchorWorld.Roots(targets.Primary));
        Assert.Equal(2, world.Log.Errors.Count); // the broken contributor, on the target and on the foreign roots
        Assert.Equal(["steam"], AnchorWorld.Ids(index.GetOwners(world.Path(@"D:\SteamLibrary\x")).Programs));
        Assert.Empty(index.GetOwners(world.Path(@"D:\Gone\x")).Programs);
    }

    [Fact]
    public async Task AC24_ProgramInstalledAfterTheFirstBuild_ForeignAfterRebuild()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo", @"C:\Program Files\Foo");
        var targets = await world.CaptureAsync("foo");
        var first = await world.IndexAsync(targets);

        world.Add("new", "New App", @"C:\Program Files\Foo\Plugins");
        var second = await world.IndexAsync(targets);

        var path = world.Path(@"C:\Program Files\Foo\Plugins\p.dll");
        Assert.Equal(["foo"], AnchorWorld.Ids(first.GetOwners(path).Programs));
        Assert.Equal(["new"], AnchorWorld.Ids(second.GetOwners(path).Programs));
    }

    [Fact]
    public async Task StorePackagesOutsideTheCatalog_ProtectedByTheirDataFolder()
    {
        using var world = new AnchorWorld();
        world.Packages.Entries =
        [
            Package("Microsoft.VCLibs.140.00_8wekyb3d8bbwe"),
            Package("Contoso.App_8wekyb3d8bbwe"),
        ];
        world.Add("pfn:Contoso.App_8wekyb3d8bbwe", "Contoso App", configure: d => d with { PackageFamilyName = "Contoso.App_8wekyb3d8bbwe" });

        var targets = await world.CaptureAsync("pfn:Contoso.App_8wekyb3d8bbwe");
        var index = await world.IndexAsync(targets);

        Assert.Equal(["index:package:Microsoft.VCLibs.140.00_8wekyb3d8bbwe"], AnchorWorld.Ids(index.Foreign));
        Assert.False(index.GetOwners(world.Path($@"{AnchorWorld.Local}\Packages\Contoso.App_8wekyb3d8bbwe\LocalState")).HasForeign);
    }

    [Fact]
    public async Task PackageManagerFailure_WholePackagesFolderForeignButTheStoreTargetKeepsItsOwn()
    {
        using var world = new AnchorWorld();
        world.Packages.Failure = new InvalidOperationException("deployment service is down");
        world.Add("pfn:Contoso.App_8wekyb3d8bbwe", "Contoso App", configure: d => d with { PackageFamilyName = "Contoso.App_8wekyb3d8bbwe" });

        var targets = await world.CaptureAsync("pfn:Contoso.App_8wekyb3d8bbwe");
        var index = await world.IndexAsync(targets);

        Assert.Equal(["index:packages"], AnchorWorld.Ids(index.GetOwners(world.Path($@"{AnchorWorld.Local}\Packages\Other.App_x\a")).Programs));
        Assert.True(index.GetOwners(world.Path($@"{AnchorWorld.Local}\Packages\Contoso.App_8wekyb3d8bbwe\a")).HasTarget);
        Assert.Single(world.Log.Warnings);
    }

    private static PackageEntry Package(string familyName) =>
        new(new PackageInfo(familyName + "_full", familyName.Split('_')[0], familyName, "8wekyb3d8bbwe", new Version(1, 0), PackageArchitecture.X64,
            PackageKind.Main, PackageSignature.Store, PackageHealth.Ok, familyName, "Publisher", null, null, null), familyName + "_full", null);

    private sealed class Contributor(string id, TargetContribution? target) : IAnchorContributor
    {
        public string Id => id;

        public IReadOnlyList<ForeignRootContribution>? Foreign { get; init; }

        public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot) =>
            target ?? throw new InvalidOperationException("broken contributor");

        public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) =>
            Foreign ?? throw new InvalidOperationException("broken contributor");
    }

    [Fact]
    public async Task P11_O7_AddInInsideOfficeWithExcelAsItsExe_ReducedTrust()
    {
        const string office = @"C:\Program Files\Microsoft Office";
        const string office16 = $@"{office}\root\Office16";
        using var world = new AnchorWorld();
        world.Files.AddFile($@"{office16}\EXCEL.EXE");
        world.Add("office", "Microsoft Office Professional", office, icon: $@"{office16}\EXCEL.EXE");
        world.Add("addin", "Power Pivot Add-in", office16, icon: $@"{office16}\EXCEL.EXE,0");

        var targets = await world.CaptureAsync("addin");
        var trust = (await world.IndexAsync(targets)).GetTargetRoots(targets.Primary).ToDictionary(r => r.Root.Path.Value, r => r.Trust);

        Assert.Equal(RootTrust.Reduced, trust[office16]);
    }

    [Fact]
    public async Task P11_O1_ForeignIconOutsideAnyRoot_ItsFolderBecomesAForeignRoot()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Tools\Barlow\barlow.ico").AddFile(@"C:\Tools\Barlow\data.bin");
        world.Add("target", "Target App");
        world.Add("bar", "Barlow", icon: @"C:\Tools\Barlow\barlow.ico");

        var index = await world.IndexAsync(await world.CaptureAsync("target"));

        Assert.Equal(["bar"], AnchorWorld.Ids(index.GetOwners(world.Path(@"C:\Tools\Barlow\data.bin")).Programs));
    }

    [Fact]
    public async Task P11_O2_ForeignRootBehindAJunctionedAncestor_TheRealFolderIsProtectedToo()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"D:\Games\Barlow\bar.exe").AddJunction(@"C:\Games", @"D:\Games");
        world.Add("target", "Target App");
        world.Add("bar", "Barlow", @"C:\Games\Barlow");

        var index = await world.IndexAsync(await world.CaptureAsync("target"));

        Assert.Equal(["bar"], AnchorWorld.Ids(index.GetOwners(world.Path(@"D:\Games\Barlow\bar.exe")).Programs));
        Assert.Equal(["bar"], AnchorWorld.Ids(index.GetOwners(world.Path(@"C:\Games\Barlow\bar.exe")).Programs));
    }
}
