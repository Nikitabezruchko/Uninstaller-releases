using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-082 AC-19 (NFR-1, NFR-2), F-029 AC-24, F-030 AC-16 on fakes. Limits are not scaled; each measured after a warm-up.</summary>
[Collection(PerformanceCollection.Name)]
public sealed class LeftoverPerformanceTests
{
    private const string Root = @"C:\Program Files\Zorbix";

    [Fact]
    public async Task F082_AC19_TwoThousandFindingsAgainstAThousandForeignPrograms_CrossCheckWithinOneSecond()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", Root);
        for (var i = 0; i < 1000; i++)
        {
            world.Anchors.Add($"p{i}", $"Product{i:D4} Suite", $@"C:\Program Files\Vendor{i % 100}\Product{i:D4}", publisher: $"Vendor{i % 100} Ltd");
        }

        var index = await world.Anchors.IndexAsync(await world.CaptureAsync("z"));
        var findings = Enumerable.Range(0, 2000)
            .Select(i => world.Anchors.Folder(i % 2 == 0 ? $@"C:\Users\alice\AppData\Roaming\Zorbix\item{i}" : $@"C:\ProgramData\Zorbix Data {i}"))
            .ToList();
        Check(); // warm-up

        var clock = Stopwatch.StartNew();
        var conflicts = Check();
        clock.Stop();

        Assert.Equal(0, conflicts);
        Assert.True(clock.Elapsed <= TimeSpan.FromSeconds(1), $"{clock.ElapsedMilliseconds} ms");

        int Check()
        {
            var resolver = new OwnershipResolver(index, []);
            return findings.Sum(f => resolver.FindConflicts(f, Confidence.Medium, []).Length);
        }
    }

    [Fact]
    public async Task F082_AC19_F029_AC24_TwentyThousandFiles_ProviderAndModeChoiceWithinOneSecondEach()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", Root);
        var files = world.Anchors.Files;
        for (var i = 0; i < 20_000; i++)
        {
            files.AddSizedFile($@"{Root}\d{i % 2000}\f{i}.bin", 1);
        }

        for (var i = 0; i < 300; i++)
        {
            files.AddDirectory($@"C:\Users\alice\AppData\Roaming\Other{i}");
        }

        for (var i = 0; i < 200; i++)
        {
            files.AddDirectory($@"C:\Program Files\Other{i}");
        }

        for (var i = 0; i < 100; i++)
        {
            files.AddDirectory($@"C:\ProgramData\Other{i}");
        }

        var targets = await world.CaptureAsync("z");
        var request = await world.RequestAsync(targets);
        var context = new ScanContext(targets, targets.All, request.Index, world.Anchors.Snapshot(), world.Anchors.Settings.Current);
        var ct = TestContext.Current.CancellationToken;
        var root = new TestProvider("root", new Candidate(
            world.Anchors.Folder(Root),
            FindingGroup.Files,
            [new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, new ProgramId("z"), Root, coversContents: true)]));
        await world.FileProvider.ScanAsync(context, ct); // warm-up
        await world.Scanner(root).ScanAsync(request, null, ct);

        var provider = Stopwatch.StartNew();
        await world.FileProvider.ScanAsync(context, ct);
        provider.Stop();
        var modes = Stopwatch.StartNew();
        var result = await world.Scanner(root).ScanAsync(request, null, ct);
        modes.Stop();

        Assert.Equal(ContentMode.Whole, Assert.Single(result.Findings).Contents!.Mode);
        Assert.Equal(20_000, result.Findings[0].SizeBytes);
        Assert.True(provider.Elapsed <= TimeSpan.FromSeconds(1), $"Provider: {provider.ElapsedMilliseconds} ms");
        Assert.True(modes.Elapsed <= TimeSpan.FromSeconds(1), $"Guard and mode choice: {modes.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task F030_AC16_FourRootsOfThreeHundredAndThreeThousandSubkeys_ProviderWithinHalfASecond()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        var registry = world.Anchors.System.Registry;
        (RegistryHive Hive, RegistryView View, string Key)[] roots =
        [
            (RegistryHive.CurrentUser, RegistryView.Registry64, "Software"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\WOW6432Node"),
            (RegistryHive.LocalMachine, RegistryView.Registry64, "SOFTWARE"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, "SOFTWARE"),
        ];
        foreach (var (hive, view, key) in roots)
        {
            for (var i = 0; i < 3000; i++)
            {
                registry.AddKey(hive, view, $@"{key}\Vendor{i % 300}\Product{i}");
            }
        }

        var targets = await world.CaptureAsync("z");
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);
        var ct = TestContext.Current.CancellationToken;
        await world.RegistryProvider.ScanAsync(context, ct); // warm-up

        var clock = Stopwatch.StartNew();
        var candidates = await world.RegistryProvider.ScanAsync(context, ct);
        clock.Stop();

        Assert.Empty(candidates);
        Assert.True(clock.Elapsed <= TimeSpan.FromMilliseconds(500), $"{clock.ElapsedMilliseconds} ms");
    }
}
