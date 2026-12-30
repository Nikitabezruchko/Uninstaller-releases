using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-030 through the scanner on fakes (S-17). "Foo" of the spec is "Zorbix" (S-07: 4 runes at least).</summary>
public sealed class RegistryLeftoverProviderTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryView V64 = RegistryView.Registry64;
    private const RegistryView V32 = RegistryView.Registry32;
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [Fact]
    public async Task UnreadableValueNames_ReportsPartialScanAndKeepsNameEvidence()
    {
        using var world = new ScanWorld();
        const string key = @"Software\Zorbix";
        world.Anchors.Add("z", "Zorbix");
        var registry = world.Anchors.System.Registry.AddKey(Cu, V64, key);
        var request = await world.RequestAsync(await world.CaptureAsync("z"));
        registry.InjectFault(FakeRegistryOperation.GetValueNames, Cu, V64, key, IoErrorKind.AccessDenied);

        var result = await world.Scanner(world.RegistryProvider).ScanAsync(request, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Incomplete, result.Status);
        Assert.Equal([FindingGroup.Registry], result.UncheckedGroups);
        Assert.Equal(Confidence.Medium, Assert.Single(result.Findings).Confidence);
        Assert.Contains(world.RegistryLog.Entries, e => e.Message.Contains(key, StringComparison.Ordinal)
            && e.Exception is SystemIoException { Kind: IoErrorKind.AccessDenied });
    }

    [Fact]
    public async Task AC01_ThreeRootsBothViews_ThreeMediumWithHiveAndView()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.System.Registry.AddKey(Cu, V64, @"Software\Zorbix").AddKey(Lm, V64, @"SOFTWARE\Zorbix").AddKey(Lm, V32, @"SOFTWARE\Zorbix");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal(3, result.Findings.Length);
        Assert.All(result.Findings, f => Assert.Equal(Confidence.Medium, f.Confidence));
        var keys = result.Findings.Select(f => ((RegistryKeyTarget)f.Target).Key).ToList();
        Assert.Contains(keys, k => k.Hive == Cu && k.OriginalView == V64);
        Assert.Contains(keys, k => k.Hive == Lm && k.OriginalView == V64 && k.PhysicalSubKey == @"SOFTWARE\Zorbix");
        Assert.Contains(keys, k => k.Hive == Lm && k.OriginalView == V32 && k.PhysicalSubKey == @"SOFTWARE\WOW6432Node\Zorbix");
    }

    [Fact]
    public async Task AC02_S04_LeftUninstallEntry_HighRootNotAFinding()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", keys: [$@"HKLM\{Uninstall}\Zorbix"]);
        world.Anchors.System.Registry.AddValue(Lm, V64, $@"{Uninstall}\Zorbix", "DisplayName", RegistryValue.String("Zorbix"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal($@"HKLM\{Uninstall}\Zorbix", ScanWorld.Text(finding.Target));
        Assert.Equal(EvidenceKind.UninstallEntryKey, Assert.Single(finding.Evidence).Kind);
        Assert.Equal(Confidence.High, finding.Confidence);
    }

    [Fact]
    public async Task AC03_ValuePointsIntoAFullRoot_HighPathKept()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", @"C:\Program Files\Zorbix", publisher: "Vendorix");
        world.Anchors.System.Registry.AddValue(Lm, V64, @"SOFTWARE\Vendorix\Zorbix", "InstallDir", RegistryValue.String(@"C:\Program Files\Zorbix"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = ScanWorld.At(result, @"HKLM\SOFTWARE\Vendorix\Zorbix");
        Assert.Equal(Confidence.High, finding!.Confidence);
        var value = Assert.Single(finding.Evidence, e => e.Kind == EvidenceKind.ValueReferencesInstallRoot);
        Assert.Equal(@"C:\Program Files\Zorbix", value.Data[EvidenceDataKeys.ReferencedPaths]);
    }

    [Fact]
    public async Task AC04_S06_PublisherKey_NotCoveringThenSkippedWhenAnotherProductIsInstalled()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("v", "Acme Viewer", publisher: "Acme Inc.");
        world.Anchors.System.Registry.AddKey(Cu, V64, @"Software\Acme\Viewer").AddKey(Cu, V64, @"Software\Acme\Studio");

        var alone = await world.LeftoversAsync(await world.CaptureAsync("v"));

        Assert.Equal(Confidence.Medium, ScanWorld.At(alone, @"HKCU\Software\Acme\Viewer")!.Confidence);
        var publisher = ScanWorld.At(alone, @"HKCU\Software\Acme");
        Assert.False(Assert.Single(publisher!.Evidence).CoversContents);
        Assert.Equal(ContentMode.IfEmpty, publisher.Contents!.Mode);
        Assert.Null(ScanWorld.At(alone, @"HKCU\Software\Acme\Studio"));

        world.Anchors.Add("s", "Acme Studio", publisher: "Acme Inc.");
        var shared = await world.LeftoversAsync(await world.CaptureAsync("v"));

        var skipped = ScanWorld.At(shared, @"HKCU\Software\Acme");
        Assert.Equal(FindingGroup.Skipped, skipped!.Group);
        Assert.Equal("s", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.Equal(FindingGroup.Registry, ScanWorld.At(shared, @"HKCU\Software\Acme\Viewer")!.Group);
    }

    [Fact]
    public async Task AC05_S06_ValuePointsAtAForeignExe_Skipped()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Add("bar", "Barlow", @"C:\Program Files\Bar");
        world.Anchors.System.Registry.AddValue(Cu, V64, @"Software\Zorbix", "Path", RegistryValue.String(@"C:\Program Files\Bar\bar.exe"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FindingGroup.Skipped, finding.Group);
        Assert.Equal("bar", Assert.Single(finding.SkipReason!.Programs).Id.Value);
    }

    [Fact]
    public async Task AC06_AC07_S04_S02_StopWordsProtectedAndDeepKeys_NeverFindingsNorListed()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("wt", "Windows Tools", publisher: "Microsoft Corporation");
        world.Anchors.Add("z", "Zorbix");
        var registry = world.Anchors.System.Registry;
        registry.AddKey(Cu, V64, @"Software\Microsoft\Zorbix").AddKey(Cu, V64, @"Software\Windows").AddKey(Cu, V64, @"Software\Tools")
            .AddKey(Lm, V64, @"SOFTWARE\Policies\Zorbix").AddKey(Cu, V64, @"Software\Classes\Zorbix.Document")
            .AddValue(Lm, V64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Zorbix", RegistryValue.String(@"C:\z.exe"))
            .AddKey(Cu, V64, @"Software\Xeno\Yaml\Zorbix");
        var recording = new RecordingRegistry(registry);
        var provider = new RegistryLeftoverProvider(recording, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new RegistryValuePathReader(world.Anchors.Normalizer), world.RegistryLog);

        var windowsTools = await world.ScanAsync(await world.CaptureAsync("wt"), provider);
        var zorbix = await world.ScanAsync(await world.CaptureAsync("z"), provider);

        Assert.Empty(windowsTools.Findings);
        Assert.Empty(zorbix.Findings);
        var listed = recording.Calls.Where(c => c.Operation == nameof(IRegistry.GetSubKeyNames)).Select(c => c.SubKey).ToList();
        Assert.DoesNotContain(listed, k => k.Contains("Policies", StringComparison.OrdinalIgnoreCase)
            || k.Contains("Classes", StringComparison.OrdinalIgnoreCase) || k.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
            || k.Contains("Xeno", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC08_ForeignUninstallRecordNamedLikeTheTarget_NotAFinding()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Add("helper", "Zorbix", keys: [$@"HKLM\{Uninstall}\Zorbix Helper"]);
        world.Anchors.System.Registry.AddValue(Lm, V64, $@"{Uninstall}\Zorbix Helper", "DisplayName", RegistryValue.String("Zorbix"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AC09_KeyNamedByTheProductCode_High()
    {
        using var world = new ScanWorld();
        const string code = "{11111111-2222-3333-4444-555555555555}";
        world.Anchors.Add("z", "Zorbix", configure: d => d with { ProductCode = code });
        world.Anchors.System.Registry.AddKey(Cu, V64, $@"Software\{code}");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(EvidenceKind.MsiProductCode, finding.Evidence[0].Kind);
        Assert.Equal(Confidence.High, finding.Confidence);
    }

    [Fact]
    public async Task AC10_PartialName_LowNotSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix Sync");
        world.Anchors.System.Registry.AddKey(Cu, V64, @"Software\Zorbix Sync Agent");

        var finding = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(Confidence.Low, finding.Confidence);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC11_KeyIsARegistryLink_NotAFindingNotEntered()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.System.Registry.AddLink(Cu, V64, @"Software\Zorbix", @"\REGISTRY\MACHINE\SOFTWARE\Microsoft");
        var recording = new RecordingRegistry(world.Anchors.System.Registry);
        var provider = new RegistryLeftoverProvider(recording, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new RegistryValuePathReader(world.Anchors.Normalizer), world.RegistryLog);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), provider);

        Assert.Empty(result.Findings);
        Assert.DoesNotContain(recording.Calls, c => c.SubKey.Equals(@"Software\Zorbix", StringComparison.OrdinalIgnoreCase) && c.Operation != nameof(IRegistry.GetKeyInfo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC12_S19_UnexpandedValue_MediumByNameOnly(bool expandable)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", "%FOO_HOME%");
        RegistryValue value = expandable ? RegistryValue.ExpandString("%FOO_HOME%") : RegistryValue.String("%FOO_HOME%");
        world.Anchors.System.Registry.AddValue(Cu, V64, @"Software\Zorbix", "Path", value);

        var finding = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(Confidence.Medium, finding.Confidence);
        Assert.False(finding.Evidence[0].Data.ContainsKey(EvidenceDataKeys.ReferencedPaths));
    }

    [Fact]
    public async Task AC14_AdditionalTarget_OwnedByItNotSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", @"C:\Program Files (x86)\Steam");
        world.Anchors.Add("gamex", "Game X", @"C:\Program Files (x86)\Steam\steamapps\common\Game X");
        world.Anchors.System.Registry.AddKey(Cu, V64, @"Software\Game X");
        var targets = await world.CaptureAsync("steam", "gamex");

        var finding = ScanWorld.At(await world.LeftoversAsync(targets), @"HKCU\Software\Game X");

        Assert.Same(targets.Additional[0], finding!.Owner);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC13_AC15_ReadOnlyExplicitViewsRealHivesCancelledFast()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        for (var i = 0; i < 300; i++)
        {
            world.Anchors.System.Registry.AddKey(Cu, V64, $@"Software\Vendor{i}\Product");
        }

        world.Anchors.System.Registry.AddKey(Cu, V64, @"Software\Zorbix\Sub");
        var recording = new RecordingRegistry(world.Anchors.System.Registry);
        var provider = new RegistryLeftoverProvider(recording, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new RegistryValuePathReader(world.Anchors.Normalizer), world.RegistryLog);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Single(result.Findings);
        Assert.All(recording.Calls, c =>
        {
            Assert.True(Enum.IsDefined(c.View) && Enum.IsDefined(c.Hive));
            Assert.Contains(c.Operation, new[] { "KeyExists", "GetKeyInfo", "GetSubKeyNames", "GetValueNames", "GetValue" });
        });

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
        Assert.True(watch.ElapsedMilliseconds <= 200, $"{watch.ElapsedMilliseconds} ms");
    }
}
