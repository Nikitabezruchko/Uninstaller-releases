using Uninstaller.Core.Anchors;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-027 FR-4..FR-7, FR-10, FR-11: what becomes an anchor of a target or a foreign root.</summary>
public sealed class AnchorExtractionTests
{
    private const string Guid1 = "{11111111-2222-3333-4444-555555555555}";

    [Fact]
    public async Task AC01_InstallLocationIconAndUninstaller_OneRootTwoExecutablesFullTrust()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo", @"C:\Program Files\Foo", "\"C:\\Program Files\\Foo\\foo.exe\",0", "\"C:\\Program Files\\Foo\\unins000.exe\" /SILENT");

        var targets = await world.CaptureAsync("foo");
        var index = await world.IndexAsync(targets);

        var anchors = targets.Primary.Anchors;
        Assert.Equal([@"C:\Program Files\Foo"], AnchorWorld.Roots(targets.Primary));
        Assert.Equal([@"C:\Program Files\Foo\foo.exe", @"C:\Program Files\Foo\unins000.exe"], anchors.Executables.Select(e => e.Value));
        Assert.All(index.GetTargetRoots(targets.Primary), r => Assert.Equal(RootTrust.Full, r.Trust));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("%FOO_DIR%", true)]
    [InlineData("%FOO_DIR%", false)]
    [InlineData(@"\", false)]
    [InlineData("Foo", false)]
    public async Task AC02_BrokenInstallLocation_NotARootS19LoggedOtherAnchorsBuilt(string location, bool expandable)
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foobar Studio", icon: @"C:\Apps\Foobar\foobar.exe", configure: d => d with { InstallLocation = AnchorWorld.Text(location, expandable) });

        var targets = await world.CaptureAsync("foo");

        var anchors = targets.Primary.Anchors;
        Assert.Equal([@"C:\Apps\Foobar"], AnchorWorld.Roots(targets.Primary));
        Assert.Equal([@"C:\Apps\Foobar\foobar.exe"], anchors.Executables.Select(e => e.Value));
        Assert.Contains("Foobar", anchors.Name.ProgramTokens);
        Assert.Contains(world.Log.Entries, e => e.Message.Contains("InstallLocation", StringComparison.Ordinal) && e.Message.Contains("S-19", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Users\alice")]
    [InlineData(@"C:\Users\alice\AppData\Roaming")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\$UninstallerQuarantine\x")]
    public async Task AC03_ProtectedInstallLocation_NeitherTargetRootNorForeignRoot(string location)
    {
        using var world = new AnchorWorld();
        world.Add("target", "Target App", location);
        world.Add("other", "Other App", location);

        var targets = await world.CaptureAsync("target");
        var index = await world.IndexAsync(targets);

        Assert.Empty(targets.Primary.Anchors.Roots);
        Assert.Empty(index.Foreign.Single(p => p.Id.Value == "other").Roots);
        Assert.Empty(index.GetOwners(world.Path(location + @"\x.dll")).Programs);
    }

    [Fact]
    public async Task AC04_MsiExecUninstall_ProductCodeWithoutSystem32RootOrExe()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Windows\System32\msiexec.exe");
        world.Add("bare", "Bare", uninstall: "MsiExec.exe /X" + Guid1);
        world.Add("full", "Full", uninstall: $@"C:\Windows\System32\msiexec.exe /I{Guid1.Replace('1', '2')}");
        world.Add("fake", "Fake", uninstall: @"C:\Tools\msiexec.exe /X{33333333-2222-3333-4444-555555555555}");

        var bare = (await world.CaptureAsync("bare")).Primary.Anchors;
        var full = (await world.CaptureAsync("full")).Primary.Anchors;
        var fake = (await world.CaptureAsync("fake")).Primary.Anchors;

        Assert.Equal([Guid1], bare.ProductCodes);
        Assert.Empty(bare.Roots);
        Assert.Empty(bare.Executables);
        Assert.Equal([Guid1.Replace('1', '2')], full.ProductCodes);
        Assert.Empty(full.Roots);
        Assert.Empty(full.Executables);
        Assert.Empty(fake.ProductCodes); // P-08 safety O-3: msiexec outside %WINDIR% is not trusted
    }

    [Fact]
    public async Task AC05_ExecutableInCommonFiles_NotATargetRootButAForeignRoot()
    {
        const string driver = @"C:\Program Files (x86)\Common Files\InstallShield\Driver\1050\Intel 32";
        using var world = new AnchorWorld();
        var command = $"\"{driver}\\IDriver.exe\" /M{Guid1}";
        world.Add("target", "Target App", uninstall: command);
        world.Add("other", "Other App", uninstall: command);

        var targets = await world.CaptureAsync("target");
        var index = await world.IndexAsync(targets);

        Assert.Empty(targets.Primary.Anchors.Roots);
        Assert.Empty(targets.Primary.Anchors.Executables);
        Assert.Equal(["other"], AnchorWorld.Ids(index.GetOwners(world.Path(driver + @"\IDriver.exe")).Programs));
    }

    [Fact]
    public async Task AC06_UnquotedUninstallString_ShortestExistingExeOrNothing()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Program Files\My App\uninst.exe");
        world.Add("found", "My App", uninstall: @"C:\Program Files\My App\uninst.exe /S");
        world.Add("missing", "Gone App", uninstall: @"C:\Program Files\Gone App\uninst.exe /S");

        var found = (await world.CaptureAsync("found")).Primary.Anchors;
        var missing = (await world.CaptureAsync("missing")).Primary.Anchors;

        Assert.Equal([@"C:\Program Files\My App\uninst.exe"], found.Executables.Select(e => e.Value));
        Assert.Equal([@"C:\Program Files\My App"], found.Roots.Select(r => r.Path.Value));
        Assert.Empty(missing.Executables);
        Assert.Empty(missing.Roots);
    }

    [Fact]
    public async Task AC07_InstallLocationIsAFile_ItsFolderIsTheRoot()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Program Files\Foo\foo.exe");
        world.Add("foo", "Foo", @"C:\Program Files\Foo\foo.exe");

        var targets = await world.CaptureAsync("foo");

        Assert.Equal([@"C:\Program Files\Foo"], AnchorWorld.Roots(targets.Primary));
    }

    [Fact]
    public async Task AC20_JunctionRoot_TargetKeepsOnlyTheLinkForeignGetsBothSides()
    {
        using var world = new AnchorWorld();
        world.Files.AddDirectory(@"D:\Bar");
        world.Files.AddJunction(@"C:\Users\alice\AppData\Local\Foo", @"C:\Windows");
        world.Files.AddJunction(@"C:\Program Files\Bar", @"D:\Bar");
        world.Add("foo", "Foo", @"C:\Users\alice\AppData\Local\Foo");
        world.Add("bar", "Bar", @"C:\Program Files\Bar");

        var targets = await world.CaptureAsync("foo");
        var index = await world.IndexAsync(targets);

        Assert.Equal([@"C:\Users\alice\AppData\Local\Foo"], AnchorWorld.Roots(targets.Primary));
        Assert.Equal([@"C:\Program Files\Bar", @"D:\Bar"], index.Foreign.Single(p => p.Id.Value == "bar").Roots.Select(r => r.Value));
        Assert.Equal(["bar"], AnchorWorld.Ids(index.GetOwners(world.Path(@"D:\Bar\x.dll")).Programs));
    }

    [Fact]
    public async Task AC27_StorePackage_PfnAndPackageDataRootNotWindowsApps()
    {
        using var world = new AnchorWorld();
        world.Add(
            "pfn:Contoso.App_8wekyb3d8bbwe",
            "Contoso App",
            @"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe",
            configure: d => d with { PackageFamilyName = "Contoso.App_8wekyb3d8bbwe", InstallerType = InstallerType.Store });

        var targets = await world.CaptureAsync("pfn:Contoso.App_8wekyb3d8bbwe");
        var index = await world.IndexAsync(targets);

        var anchors = targets.Primary.Anchors;
        Assert.Equal(["Contoso.App_8wekyb3d8bbwe"], anchors.PackageFamilyNames);
        Assert.Equal([new AnchorRoot(world.Path($@"{AnchorWorld.Local}\Packages\Contoso.App_8wekyb3d8bbwe"), AnchorRootSource.PackageData)], anchors.Roots);
        Assert.Equal(RootTrust.Full, index.GetTargetRoots(targets.Primary).Single().Trust);
    }

    [Fact]
    public async Task ExpandableInstallLocation_IsExpandedOnce()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo", configure: d => d with { InstallLocation = AnchorWorld.Text(@"%ProgramFiles%\Foo", expandable: true) });

        var targets = await world.CaptureAsync("foo");

        Assert.Equal([@"C:\Program Files\Foo"], AnchorWorld.Roots(targets.Primary));
    }

    [Fact]
    public async Task SecondaryRegistration_ItsInstallLocationIsAForeignRootToo()
    {
        // P-07/P-08 safety O-2: the merged Data keeps only the first InstallLocation; the index must see every registration.
        using var world = new AnchorWorld();
        var first = new ProgramData { DisplayName = "Shared", InstallLocation = AnchorWorld.Text(@"C:\Program Files\Shared64") };
        var second = new ProgramData { DisplayName = "Shared", InstallLocation = AnchorWorld.Text(@"C:\Program Files (x86)\Shared32") };
        world.Replace(new InstalledProgram(new ProgramId("msi"), "Shared", "registry", first.FillFrom(second), [], ProgramTraits.None, InstallPathState.Present)
        {
            Registrations = [first, second],
        });
        world.Add("target", "Target App");

        var index = await world.IndexAsync(await world.CaptureAsync("target"));

        Assert.Equal(["msi"], AnchorWorld.Ids(index.GetOwners(world.Path(@"C:\Program Files (x86)\Shared32\a.dll")).Programs));
    }
}
