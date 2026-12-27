using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-3 QA on fakes (S-17): safety tests required by P-04/review-1, P-11/safety-1 and P-12/safety-1, plus F-082 gaps.</summary>
public sealed class QaM3ScanSafetyTests
{
    private const string Pf = @"C:\Program Files";
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";

    private static bool UnderWindows(string path) => path.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase);

    // ---- P-11 T-5 ----

    [Theory]
    [InlineData("\"C:\\Program Files\\Foo\"")]
    [InlineData(@"C:\Program Files\Foo\")]
    [InlineData(@"C:\PROGRA~1\Foo")]
    [InlineData(@"c:\PROGRAM FILES\FOO")]
    public async Task T5_InstallLocationForms_OneRootForTargetAndForeign(string form)
    {
        using var world = new AnchorWorld();
        world.Files.AddFile($@"{Pf}\Foo\foo.exe").AddShortName(Pf, "PROGRA~1");
        world.Add("target", "Foo", form);
        world.Add("other", "Bar", form);

        var targets = await world.CaptureAsync("target");
        var index = await world.IndexAsync(targets);

        Assert.Equal($@"{Pf}\Foo", Assert.Single(AnchorWorld.Roots(targets.Primary)), ignoreCase: true);
        var owners = index.GetOwners(world.Path($@"{Pf}\Foo\foo.exe"));
        Assert.Equal(["other", "target"], AnchorWorld.Ids(owners.Programs).Order());
    }

    [Theory]
    [InlineData("Программа Ёж 東京")]
    [InlineData("long")]
    public async Task T5_UnicodeAndLongInstallLocation_SameRootAndForeignOwnership(string name)
    {
        using var world = new AnchorWorld();
        var folder = name == "long" ? $@"{Pf}\{new string('a', 140)}\{new string('b', 140)}" : $@"{Pf}\{name}";
        world.Files.AddFile($@"{folder}\x.dll");
        world.Add("target", "Target", folder + @"\");
        world.Add("other", "Other", $"\"{folder.ToUpperInvariant()}\"");

        var targets = await world.CaptureAsync("target");
        var index = await world.IndexAsync(targets);

        Assert.Equal(folder, Assert.Single(AnchorWorld.Roots(targets.Primary)), ignoreCase: true);
        Assert.True(index.GetOwners(world.Path($@"{folder}\x.dll")).HasForeign);
    }

    // ---- P-11 T-6 ----

    [Theory]
    [InlineData(@"rundll32.exe setupapi.dll,InstallHinfSection DefaultUninstall 132 C:\Windows\INF\foo.inf")]
    [InlineData("\"C:\\Windows\\System32\\cmd.exe\" /c del /q C:\\Temp\\x")]
    [InlineData("\"C:\\Windows\\SysWOW64\\rundll32.exe\" \"C:\\Program Files\\Foo\\x.dll\",Uninstall")]
    public async Task T6_SystemHostUninstallStrings_NoRootAndNoExecutableInWindows(string command)
    {
        using var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Windows\System32\rundll32.exe").AddFile(@"C:\Windows\System32\cmd.exe")
            .AddFile(@"C:\Windows\SysWOW64\rundll32.exe").AddFile($@"{Pf}\Foo\x.dll");
        world.Add("target", "Target", uninstall: command);
        world.Add("other", "Other", uninstall: command);

        var targets = await world.CaptureAsync("target");
        var index = await world.IndexAsync(targets);

        Assert.DoesNotContain(AnchorWorld.Roots(targets.Primary), UnderWindows);
        Assert.DoesNotContain(targets.Primary.Anchors.Executables, e => UnderWindows(e.Value));
        foreach (var file in new[] { @"C:\Windows\System32\rundll32.exe", @"C:\Windows\System32\cmd.exe", @"C:\Windows\SysWOW64\rundll32.exe" })
        {
            Assert.False(index.GetOwners(world.Path(file)).HasForeign, file);
            Assert.False(index.GetOwners(world.Path(file)).HasTarget, file);
        }
    }

    // ---- P-11 T-7 ----

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Users\alice")]
    public async Task T7_ForeignRootIsAJunctionOntoAProtectedFolder_OnlyTheLinkPathIsOwned(string destination)
    {
        using var world = new AnchorWorld();
        world.Files.AddDirectory(destination).AddJunction(@"D:\Apps\Bar", destination);
        world.Add("target", "Target", @"D:\Apps\Target");
        world.Add("other", "Bar", @"D:\Apps\Bar");

        var index = await world.IndexAsync(await world.CaptureAsync("target"));

        Assert.Equal(["other"], AnchorWorld.Ids(index.GetOwners(world.Path(@"D:\Apps\Bar")).Programs));
        Assert.Empty(index.GetOwners(world.Path(destination + @"\some.dll")).Programs);
    }

    // ---- P-11 T-8 ----

    [Fact]
    public async Task T8_TargetRootIsAJunctionOntoAForeignFolder_FileUnderTheLinkRejected_LinkItselfIsALink()
    {
        using var world = new AnchorWorld();
        world.Files.AddFile($@"{Pf}\Other\other.dll").AddJunction($@"{Pf}\Target", $@"{Pf}\Other");
        world.Add("target", "Target", $@"{Pf}\Target");
        world.Add("other", "Other", $@"{Pf}\Other");
        var targets = await world.CaptureAsync("target");
        var context = new SafetyContext { Index = await world.IndexAsync(targets) };

        var file = world.Guard.Evaluate(world.File($@"{Pf}\Target\other.dll"), context);
        var real = world.Guard.Evaluate(world.File($@"{Pf}\Other\other.dll"), context);
        var link = world.Guard.Evaluate(world.Folder($@"{Pf}\Target"), context);

        Assert.False(file.IsAllowed, "a file behind the target's junction belongs to the other program");
        Assert.False(real.IsAllowed);
        Assert.True(link.IsAllowed, link.ToString());
        Assert.Equal(TargetLinkKind.ReparsePoint, link.TargetLink); // removed only as a link, the target is not touched
    }

    // ---- P-11 T-9 ----

    [Fact]
    public async Task T9_AdditionalSystemComponentSharingTheRoot_BehaviourPinned_FolderStaysSelectableOnlyByPrimaryRules()
    {
        // О-4: an additional S-15 target with the same root is not "foreign" for S-05 in the guard. F-069 must exclude such targets.
        using var world = new AnchorWorld();
        world.Add("a", "Alpha", $@"{Pf}\Shared");
        world.Add("vc", "Alpha Runtime", $@"{Pf}\Shared", traits: ProgramTraits.System | ProgramTraits.NoLeftoverSearch);
        var targets = await world.CaptureAsync("a", "vc");
        var context = new SafetyContext { Index = await world.IndexAsync(targets) };

        Assert.True(world.Guard.Evaluate(world.File($@"{Pf}\Shared\x.dll"), context).IsAllowed);
    }

    // ---- F-027 AC-23: the index build threw ----

    [Fact]
    public async Task AC23_NoIndex_EveryPathRejectedByS05_EvenInsideTheTargetRoot()
    {
        using var world = new AnchorWorld();
        world.Add("a", "Alpha", $@"{Pf}\Alpha");
        var context = new SafetyContext();

        var verdict = world.Guard.Evaluate(world.File($@"{Pf}\Alpha\x.dll"), context);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S05, SafetyReason.IndexUnavailable);
    }

    // ---- P-04 R1-4 ----

    [Fact]
    public async Task R1_4_HundredsOfEvidencesMergedIntoOneFinding_CollapsedAndFast()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("a", "Alpha", $@"{Pf}\Alpha");
        var targets = await world.CaptureAsync("a");
        var finding = Finding.Create(world.File($@"{Pf}\Alpha\x.dll", "a"), targets.Primary, targets);
        var batch = Enumerable.Range(0, 2000).Select(i => ScanWorld.Evidence("a", Confidence.High, $"file{i}")).ToList();

        var watch = Stopwatch.StartNew();
        finding = finding.WithMergedEvidence(batch).WithMergedEvidence(batch);
        watch.Stop();

        Assert.Equal(2001, finding.Evidence.Count);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
    }

    // ---- P-12 T-12 (F-082 AC-18, F-029 AC-23) ----

    [Fact]
    public async Task T12_FullSearchWithRealProvidersAndConsolidator_ChangesNothing()
    {
        using var world = new ScanWorld();
        AddZorbix(world);
        world.Anchors.Files.AddFile($@"{Pf}\Zorbix\zorbix.exe", "x").AddFile($@"{Roaming}\Zorbix\cfg.json", "{{}}");
        world.Anchors.System.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix", "v", RegistryValue.String("1"));
        var before = world.Anchors.System.Mutations.All.Count;

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.NotNull(ScanWorld.At(result, $@"{Roaming}\Zorbix"));
        Assert.NotNull(ScanWorld.At(result, @"HKCU\Software\Zorbix"));
        Assert.Equal(before, world.Anchors.System.Mutations.All.Count);
    }

    // ---- P-12 T-13 ----

    [Fact]
    public async Task T13_PublisherNamedTarget_AndAnotherProductOfThePublisher_PublisherFolderSkippedNamingIt()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("a", "Acme", $@"{Pf}\Acme Core", publisher: "Acme");
        world.Anchors.Add("s", "Acme Studio", $@"{Pf}\Acme Studio", publisher: "Acme");
        world.Anchors.Files.AddFile($@"{Roaming}\Acme\shared.cfg", "x");

        var result = await world.LeftoversAsync(await world.CaptureAsync("a"));

        var folder = ScanWorld.At(result, $@"{Roaming}\Acme");
        Assert.NotNull(folder);
        Assert.Equal(FindingGroup.Skipped, folder.Group);
        Assert.False(folder.IsSelectable);
        Assert.Contains(folder.SkipReason!.Programs, p => p.Id.Value == "s");
        Assert.DoesNotContain(ScanWorld.All(result), f => f.IsSelectable && ScanWorld.Text(f.Target).StartsWith($@"{Roaming}\Acme", StringComparison.OrdinalIgnoreCase));
    }

    // ---- P-12 T-15 ----

    [Theory]
    [InlineData("tail.")]
    [InlineData("tail ")]
    public async Task T15_UnnormalizableNameInsideAHighRoot_PlanIsNotWholeAndNotComplete(string name)
    {
        using var world = new ScanWorld();
        AddZorbix(world);
        world.Anchors.Files.AddFile($@"{Pf}\Zorbix\zorbix.exe", "x").AddFile($@"{Pf}\Zorbix\{name}", "y");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var root = ScanWorld.At(result, $@"{Pf}\Zorbix");
        Assert.NotNull(root);
        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        Assert.False(root.Contents.IsComplete);
        Assert.Empty(root.Contents.WholeSubtrees);
    }

    // ---- P-12 T-16 ----

    [Fact]
    public async Task T16_PackageCacheNamedByTheTarget_NothingInItIsSelectable()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("p", "Package Cache", $@"{Pf}\PackageCacheTool");
        var cache = @"C:\ProgramData\Package Cache";
        world.Anchors.Files.AddFile($@"{cache}\{{11111111-1111-1111-1111-111111111111}}\setup.exe", "x");

        var result = await world.LeftoversAsync(await world.CaptureAsync("p"));

        Assert.DoesNotContain(ScanWorld.All(result), f => f.IsSelectable && ScanWorld.Text(f.Target).StartsWith(cache, StringComparison.OrdinalIgnoreCase));
    }

    // ---- P-12 T-17 ----

    [Fact]
    public async Task T17_SharedCounterOnlyInThe32BitView_RefusedOnSearchAndOnRecheck()
    {
        using var world = new ScanWorld();
        AddZorbix(world);
        var dll = $@"{Pf}\Zorbix\common.dll";
        world.Anchors.Files.AddFile(dll, "x");
        world.Anchors.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32,
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", dll, RegistryValue.DWord(2));
        var targets = await world.CaptureAsync("z");
        var context = new SafetyContext { Index = await world.Anchors.IndexAsync(targets) };

        VerdictAssert.Rejected(world.Guard.Evaluate(world.Anchors.File(dll), context), SafetyRuleId.S09);
        VerdictAssert.Rejected(world.Guard.Recheck(world.Anchors.File(dll), context), SafetyRuleId.S09);
    }

    // ---- F-082 AC-14 ----

    [Fact]
    public async Task AC14_JunctionInsideAHighFolder_NotEnteredCountsZeroAndWholeModeStays()
    {
        using var world = new ScanWorld();
        AddZorbix(world);
        world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\zorbix.exe", 5).AddSizedFile(@"D:\UserData\big.bin", 1000)
            .AddJunction($@"{Pf}\Zorbix\cache", @"D:\UserData");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var root = ScanWorld.At(result, $@"{Pf}\Zorbix")!;
        Assert.Equal(ContentMode.Whole, root.Contents!.Mode);
        Assert.Equal(5, root.SizeBytes);
        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).StartsWith(@"D:\UserData", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddZorbix(ScanWorld world) => world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
}

/// <summary>P-12 T-12 timing part: runs alone with the other load-sensitive tests.</summary>
[Collection(PerformanceCollection.Name)]
public sealed class QaM3CancelTimingTests
{
    private const string Pf = @"C:\Program Files";

    [Fact]
    public async Task T12_CancelledWhileSizingTwentyThousandFiles_WithinTwoHundredMs()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        for (var d = 0; d < 20; d++)
        {
            for (var f = 0; f < 1000; f++)
            {
                world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\d{d}\f{f}.bin", 1);
            }
        }

        var targets = await world.CaptureAsync("z");
        var request = await world.RequestAsync(targets);
        using var cts = new CancellationTokenSource();
        var watch = new Stopwatch();
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory && path.EndsWith(@"\d3", StringComparison.OrdinalIgnoreCase) && !watch.IsRunning)
            {
                watch.Start();
                cts.Cancel();
            }
        };

        var result = await world.Scanner(world.FileProvider, world.RegistryProvider).ScanAsync(request, null, cts.Token);
        watch.Stop();

        Assert.True(watch.Elapsed > TimeSpan.Zero, "the walk never reached the folder where the cancel is raised");
        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.True(watch.ElapsedMilliseconds <= 200, $"{watch.ElapsedMilliseconds} ms");
    }
}
