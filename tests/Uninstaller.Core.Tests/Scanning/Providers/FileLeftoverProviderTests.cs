using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>
/// F-029 through the scanner (real guard with S-05/S-09, S-06, S-10) on fakes (S-17). "Foo" of the spec is "Zorbix" here: S-07 needs
/// at least 4 runes for an exact name or a token.
/// </summary>
public sealed class FileLeftoverProviderTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";
    private const string Local = @"C:\Users\alice\AppData\Local";
    private const string LocalLow = @"C:\Users\alice\AppData\LocalLow";
    private const string Temp = @"C:\Users\alice\AppData\Local\Temp";
    private const string Pf = @"C:\Program Files";
    private const string Pf86 = @"C:\Program Files (x86)";

    [Theory]
    [InlineData(IoErrorKind.NotFound, ScanStatus.Completed)]
    [InlineData(IoErrorKind.Other, ScanStatus.Incomplete)]
    public async Task InstallRootMetadataFailure_ReportsOnlyUnreadableRoot(IoErrorKind error, ScanStatus status)
    {
        using var world = new ScanWorld();
        const string root = Pf + @"\Zorbix";
        world.Anchors.Add("z", "Zorbix", root);
        world.Anchors.Files.AddDirectory(root);
        var request = await world.RequestAsync(await world.CaptureAsync("z"));
        world.Anchors.Files.InjectFault(FakeFileSystemOperation.GetEntry, root, error);

        var result = await world.Scanner(world.FileProvider).ScanAsync(request, null, CancellationToken.None);

        Assert.Equal(status, result.Status);
        Assert.Equal(status == ScanStatus.Incomplete ? [FindingGroup.Files] : [], result.UncheckedGroups);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(root, ScanWorld.Text(finding.Target));
        Assert.Equal(Confidence.Medium, finding.Confidence);
    }

    [Fact]
    public async Task AC01_RootWithTenFiles_HighCoveringWholeSizeOfTheFilesSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        for (var i = 0; i < 10; i++)
        {
            world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\f{i}.bin", 100 + i);
        }

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var root = Assert.Single(result.Findings);
        Assert.Equal($@"{Pf}\Zorbix", ScanWorld.Text(root.Target));
        Assert.Equal(Confidence.High, root.Confidence);
        Assert.Contains(root.Evidence, e => e.Kind == EvidenceKind.PathInsideInstallRoot && e.CoversContents);
        Assert.Equal(1045, root.SizeBytes);
        Assert.True(root.IsSelectedByDefault);
        Assert.Equal(ContentMode.Whole, root.Contents!.Mode);
    }

    [Fact]
    public async Task AC02_ExactNameInFiveStandardLocations_FiveMediumFindings()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        string[] folders = [$@"{Roaming}\Zorbix", $@"{Local}\Zorbix", $@"{LocalLow}\Zorbix", @"C:\ProgramData\Zorbix", $@"{Temp}\Zorbix"];
        foreach (var folder in folders)
        {
            world.Anchors.Files.AddDirectory(folder);
        }

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal(folders.Order(StringComparer.OrdinalIgnoreCase), result.Findings.Select(f => ScanWorld.Text(f.Target)).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(result.Findings, f =>
        {
            Assert.Equal(Confidence.Medium, f.Confidence);
            Assert.Equal(EvidenceKind.ExactProgramName, Assert.Single(f.Evidence).Kind);
        });
    }

    [Fact]
    public async Task AC03_PublisherFolder_NotCoveringOtherProductNotAFinding()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("v", "Acme Viewer", publisher: "Acme Inc.");
        world.Anchors.Files.AddFile($@"{Roaming}\Acme\Viewer\settings.ini").AddFile($@"{Roaming}\Acme\Other\data.bin");

        var result = await world.LeftoversAsync(await world.CaptureAsync("v"));

        var viewer = ScanWorld.At(result, $@"{Roaming}\Acme\Viewer");
        Assert.Equal(Confidence.Medium, viewer!.Confidence);
        var publisher = ScanWorld.At(result, $@"{Roaming}\Acme");
        Assert.Equal(EvidenceKind.ExactPublisherName, Assert.Single(publisher!.Evidence).Kind);
        Assert.False(publisher.Evidence[0].CoversContents);
        Assert.Equal(ContentMode.IfEmpty, publisher.Contents!.Mode);
        Assert.Null(ScanWorld.At(result, $@"{Roaming}\Acme\Other"));
    }

    [Fact]
    public async Task AC04_AC06_WordBoundaryAndStopWords()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix 2.1 (x64)");
        world.Anchors.Add("dt", "Data Tools");
        foreach (var name in new[] { "Zorbix", "ZorbixBar Tools", "Zorbixbar", "Data", "Tools" })
        {
            world.Anchors.Files.AddDirectory($@"{Roaming}\{name}");
        }

        var zorbix = await world.LeftoversAsync(await world.CaptureAsync("z"));
        var dataTools = await world.LeftoversAsync(await world.CaptureAsync("dt"));

        Assert.Equal([$@"{Roaming}\Zorbix"], zorbix.Findings.Select(f => ScanWorld.Text(f.Target)));
        Assert.Equal(Confidence.Medium, zorbix.Findings[0].Confidence);
        Assert.Empty(dataTools.Findings);
    }

    [Fact]
    public async Task AC05_PartialName_LowNotSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix Sync");
        world.Anchors.Files.AddDirectory($@"{Local}\Zorbix Sync Helper");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(Confidence.Low, finding.Confidence);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC07_BuiltInCommonPublisher_NotAFindingProductInsideFound()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("crd", "Chrome Remote Desktop", publisher: "Google LLC");
        world.Anchors.Files.AddFile($@"{Local}\Google\Chrome Remote Desktop\host.json").AddDirectory($@"{Local}\Google\Chrome");

        var result = await world.LeftoversAsync(await world.CaptureAsync("crd"));

        Assert.Null(ScanWorld.At(result, $@"{Local}\Google"));
        Assert.Equal(Confidence.Medium, ScanWorld.At(result, $@"{Local}\Google\Chrome Remote Desktop")!.Confidence);
    }

    [Fact]
    public async Task AC08_S05_DiscordAndSteam_NothingInTheGameFolder()
    {
        using var world = new ScanWorld();
        const string game = $@"{Pf86}\Steam\steamapps\common\Game X";
        world.Anchors.Add("discord", "Discord", $@"{Local}\Discord", publisher: "Discord Inc.");
        world.Anchors.Add("steam", "Steam", $@"{Pf86}\Steam", publisher: "Valve");
        world.Anchors.Add("gamex", "Game X", game);
        world.Anchors.Files.AddFile($@"{Local}\Discord\app.exe").AddFile($@"{game}\discord-rpc.dll").AddFile($@"{game}\discord\cache.bin");

        var result = await world.LeftoversAsync(await world.CaptureAsync("discord"));

        Assert.All(ScanWorld.All(result), f => Assert.StartsWith($@"{Local}\Discord", ScanWorld.Text(f.Target), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Findings, f => ScanWorld.Text(f.Target).Equals($@"{Local}\Discord", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC09_S13_JunctionToWindowsIsTheLinkItself_JunctionInsideARootIsNotEntered()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Files.AddFile(@"C:\Windows\System32\kernel32.dll");
        world.Anchors.Files.AddJunction($@"{Local}\Zorbix", @"C:\Windows");
        world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\a.bin", 10).AddJunction($@"{Pf}\Zorbix\cache", @"D:\UserData");
        world.Anchors.Files.AddSizedFile(@"D:\UserData\big.bin", 1_000_000);
        var listed = new List<string>();
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var link = ScanWorld.At(result, $@"{Local}\Zorbix");
        Assert.Equal(0, link!.SizeBytes);
        Assert.Null(link.Contents);
        var root = ScanWorld.At(result, $@"{Pf}\Zorbix");
        Assert.Equal(10, root!.SizeBytes);
        Assert.Equal(ContentMode.Whole, root.Contents!.Mode); // F-082 AC-14: the link goes as a link
        Assert.DoesNotContain(listed, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"D:\UserData", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("")]
    [InlineData("%FOO_HOME%")]
    public async Task AC10_S19_EmptyOrUnexpandedInstallLocation_NoSuchPathNameSearchWorks(string location)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", location);
        world.Anchors.Files.AddDirectory($@"{Roaming}\Zorbix");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal([$@"{Roaming}\Zorbix"], result.Findings.Select(f => ScanWorld.Text(f.Target)));
    }

    [Fact]
    public async Task AC11_S03_InstallLocationIsProgramFiles_OnlyTheNamedFolder()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", Pf);
        for (var i = 0; i < 30; i++)
        {
            world.Anchors.Add($"p{i}", $"Product{i}", $@"{Pf}\Product{i}");
            world.Anchors.Files.AddFile($@"{Pf}\Product{i}\p.exe");
        }

        world.Anchors.Files.AddFile($@"{Pf}\Zorbix\z.dll");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal($@"{Pf}\Zorbix", ScanWorld.Text(finding.Target));
        Assert.Equal(Confidence.Medium, finding.Confidence);
    }

    [Fact]
    public async Task AC12_S05_VendorFolderWithForeignProduct_NotWholeNotSelectedNothingInTheProduct()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("tool", "Acme Tool", $@"{Pf}\Acme");
        world.Anchors.Add("studio", "Acme Studio", $@"{Pf}\Acme\Studio");
        world.Anchors.Files.AddFile($@"{Pf}\Acme\Shared\lib.dll").AddFile($@"{Pf}\Acme\Studio\studio.exe");

        var result = await world.LeftoversAsync(await world.CaptureAsync("tool"));

        var vendor = ScanWorld.At(result, $@"{Pf}\Acme");
        Assert.NotNull(vendor);
        Assert.False(vendor.IsSelectedByDefault);
        Assert.NotEqual(ContentMode.Whole, vendor.Contents?.Mode);
        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).StartsWith($@"{Pf}\Acme\Studio", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC13_S06_TwoProgramsOneFolder_SkippedPossiblyOwnedByB()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("a", "Alpha Editor", $@"{Pf}\Shared");
        world.Anchors.Add("b", "Bravo Viewer", $@"{Pf}\Shared");
        world.Anchors.Files.AddFile($@"{Pf}\Shared\x.dll");

        var result = await world.LeftoversAsync(await world.CaptureAsync("a"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FindingGroup.Skipped, finding.Group);
        Assert.False(finding.IsSelectable);
        Assert.Equal("b", Assert.Single(finding.SkipReason!.Programs).Id.Value);
    }

    [Fact]
    public async Task AC14_S09_SharedDllCounterTwoAndEightDotThreeName_ElementWiseOwnDllIncluded()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\common.dll", 7).AddSizedFile($@"{Pf}\Zorbix\own.dll", 5)
            .AddSizedFile($@"{Pf}\Zorbix\short.dll", 3).AddShortName(Pf, "PROGRA~1");
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
        world.Anchors.System.Registry
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, $@"{Pf}\Zorbix\common.dll", RegistryValue.DWord(2))
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, $@"{Pf}\Zorbix\own.dll", RegistryValue.DWord(1))
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, key, @"C:\PROGRA~1\Zorbix\short.dll", RegistryValue.DWord(3));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var root = Assert.Single(result.Findings);
        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        Assert.Equal(
            [$@"{Pf}\Zorbix\common.dll", $@"{Pf}\Zorbix\short.dll"],
            root.Contents.Excluded.Select(e => ScanWorld.Text(e.Target)).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(root.Contents.Excluded, e => Assert.Equal(("S-09", ExclusionReason.SafetyRule), (e.RuleCode, e.Reason)));
        Assert.Equal(5, root.SizeBytes);
        Assert.Contains(world.Anchors.GuardLog.Entries, e => e.Message.Contains("S-09", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC18_E5_OnlyTheCurrentUserProfile()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Files.AddDirectory($@"{Roaming}\Zorbix").AddDirectory(@"C:\Users\bob\AppData\Roaming\Zorbix");
        var listed = new List<string>();
        world.Anchors.Files.OnOperation = (operation, path) => { lock (listed) { listed.Add(path); } };

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal([$@"{Roaming}\Zorbix"], result.Findings.Select(f => ScanWorld.Text(f.Target)));
        Assert.DoesNotContain(listed, p => p.StartsWith(@"C:\Users\bob", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC19_S02_OnlyKnownLocationsAreListed()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        string[] elsewhere = [@"C:\Zorbix", @"D:\Zorbix", @"C:\Users\alice\Documents\Zorbix", $@"{Roaming}\Xeno\Yaml\Zorbix"];
        foreach (var folder in elsewhere)
        {
            world.Anchors.Files.AddFile($@"{folder}\data.bin");
        }

        world.Anchors.Files.AddFile($@"{Roaming}\Zorbix\sub\x.bin");
        var listed = new List<string>();
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal([$@"{Roaming}\Zorbix"], result.Findings.Select(f => ScanWorld.Text(f.Target)));
        string[] allowed =
        [
            @"C:\", @"C:\Users", @"C:\Users\alice", @"C:\Users\alice\AppData", Roaming, Local, LocalLow, Temp, $@"{Local}\Programs",
            Pf, Pf86, $@"{Pf}\Common Files", $@"{Pf86}\Common Files", @"C:\ProgramData", $@"{Roaming}\Zorbix", $@"{Roaming}\Zorbix\sub",
        ];
        Assert.All(listed, p => Assert.Contains(p, allowed, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC20_VirtualStoreMirrorOfAProgramFilesRoot_High()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf86}\Zorbix");
        world.Anchors.Files.AddFile($@"{Pf86}\Zorbix\z.exe").AddFile($@"{Local}\VirtualStore\Program Files (x86)\Zorbix\z.ini");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var mirror = ScanWorld.At(result, $@"{Local}\VirtualStore\Program Files (x86)\Zorbix");
        Assert.Equal(Confidence.High, mirror!.Confidence);
        Assert.Equal(EvidenceKind.VirtualStoreMirror, Assert.Single(mirror.Evidence).Kind);
    }

    [Fact]
    public async Task AC21_AdditionalTarget_OwnedByItNotSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", $@"{Pf86}\Steam");
        world.Anchors.Add("gamex", "Game X", $@"{Pf86}\Steam\steamapps\common\Game X");
        world.Anchors.Files.AddDirectory($@"{Roaming}\Game X");

        var targets = await world.CaptureAsync("steam", "gamex");
        var result = await world.LeftoversAsync(targets);

        var finding = ScanWorld.At(result, $@"{Roaming}\Game X");
        Assert.Same(targets.Additional[0], finding!.Owner);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC22_RootOnANetworkVolume_ProposedNotWalkedSizeUnknown()
    {
        using var world = new ScanWorld();
        world.Anchors.System.Environment.AddVolume(@"\\server\share\", VolumeKind.Network);
        world.Anchors.Add("z", "Zorbix", @"\\server\share\Zorbix");
        world.Anchors.Files.AddFile(@"\\server\share\Zorbix\z.exe").AddFile(@"\\server\share\Zorbix\sub\deep.bin");
        var listed = new List<string>();
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        // F-083 rejects network roots before consolidation. Independently exercise F-029's no-walk fallback.
        var guarded = await world.LeftoversAsync(await world.CaptureAsync("z"));
        Assert.Empty(guarded.Findings);
        Assert.Contains(world.Log.Entries, e => e.Message.Contains("S-12", StringComparison.Ordinal));

        var guard = Substitute.For<ISafetyGuard>();
        guard.Evaluate(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(call => SafetyVerdict.Allow(call.Arg<FindingTarget>()));
        world.GuardOverride = guard;
        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = ScanWorld.At(result, @"\\server\share\Zorbix");
        Assert.Null(finding!.SizeBytes);
        Assert.Equal(ContentMode.IfEmpty, finding.Contents!.Mode);
        Assert.False(finding.Contents.IsComplete);
        Assert.Equal(ExclusionReason.NotWalked, Assert.Single(finding.Contents.Excluded).Reason);
        Assert.DoesNotContain(@"\\server\share\Zorbix\sub", listed, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task P04_O5_SecondLevelInsideAForeignNamedFolder_IsNotAStandardLocation()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", publisher: "Kappa Labs");
        world.Anchors.Files.AddDirectory($@"{Roaming}\Kappa Labs\Zorbix");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal(Confidence.Medium, ScanWorld.At(result, $@"{Roaming}\Kappa Labs\Zorbix")!.Confidence);
        Assert.Equal(EvidenceKind.ExactPublisherName, ScanWorld.At(result, $@"{Roaming}\Kappa Labs")!.Evidence[0].Kind);
    }
}
