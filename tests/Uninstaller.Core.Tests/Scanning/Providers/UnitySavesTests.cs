using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Contents;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>P-100: the company folder of a Unity game is proven by its app.info, read before the uninstall (fakes, S-17).</summary>
public sealed class UnitySavesTests
{
    private const string LocalLow = @"C:\Users\alice\AppData\LocalLow";
    private const string Root = @"D:\SUPERHOT";
    private const string Studio = $@"{LocalLow}\SUPERHOT_Team";
    private const string Game = $@"{Studio}\SUPERHOT";

    private static ScanWorld World(string? appInfo = "SUPERHOT_Team\nSUPERHOT")
    {
        var w = new ScanWorld();
        w.Anchors.Contributors.Add(new UnityAppInfoAnchorContributor(
            w.Anchors.System.FileSystem, w.Anchors.Normalizer, new ListLogger<UnityAppInfoAnchorContributor>()));
        w.Anchors.Add("g", "SUPERHOT", location: Root, publisher: "SUPERHOT Sp. z.o.o", traits: ProgramTraits.Game);
        w.Anchors.Add("sdk", "Windows Team Extension SDK", publisher: "Microsoft Corporation");
        w.Anchors.Add("we", "Wallpaper Engine", publisher: "Wallpaper Engine Team");
        w.Anchors.Files.AddDirectory($@"{Root}\SUPERHOT_Data").AddFile($@"{Game}\super.hot").AddFile($@"{Game}\super_2.hot");
        if (appInfo is not null)
        {
            w.Anchors.Files.AddFile($@"{Root}\SUPERHOT_Data\app.info", Encoding.UTF8.GetBytes(appInfo));
        }

        return w;
    }

    private static Task<ScanResult> Scan(ScanWorld w, RemovalTargets targets) => w.ScanAsync(targets, w.FileProvider,
        new GameSaveLeftoverProvider(w.Anchors.System.Environment, w.Anchors.System.FileSystem, w.Anchors.Normalizer,
            new ListLogger<GameSaveLeftoverProvider>()));

    private static async Task<ScanResult> Uninstalled(ScanWorld w)
    {
        var targets = await w.CaptureAsync("g"); // app.info is read here, before the game is gone (and never later)
        return await Scan(w, targets);
    }

    private static List<Finding> InLocalLow(ScanResult result) =>
        [.. ScanWorld.All(result).Where(f => ScanWorld.Text(f.Target).StartsWith(LocalLow, StringComparison.OrdinalIgnoreCase))];

    private static void AssertRefusedAsBefore(ScanResult result)
    {
        Assert.Null(ScanWorld.At(result, Game));
        var studio = ScanWorld.At(result, Studio);
        Assert.False(studio!.IsSelectable);
        Assert.Equal(FindingGroup.Skipped, studio.Group);
    }

    [Fact]
    public async Task ProvenCompany_OnlyTheGameFolder_InSaves_Selected()
    {
        using var w = World();

        var result = await Uninstalled(w);

        var saves = Assert.Single(InLocalLow(result));
        Assert.Equal(Game, ScanWorld.Text(saves.Target), ignoreCase: true);
        Assert.Equal(FindingGroup.Saves, saves.Group);
        Assert.Null(saves.SkipReason);
        Assert.True(saves.IsSelectedByDefault);
        Assert.Equal(Confidence.Medium, saves.Confidence);
    }

    [Fact]
    public async Task NoAppInfo_AsBefore_StudioSkipped()
    {
        using var w = World(appInfo: null);

        AssertRefusedAsBefore(await Uninstalled(w));
    }

    [Theory]
    [InlineData("SUPERHOT_Team")] // one line
    [InlineData("SUPERHOT_Team\n..")]
    [InlineData("SUPERHOT_Team\nSUPERHOT\\..\\x")]
    [InlineData("..\nSUPERHOT")]
    [InlineData("SUPERHOT_Team\nSUPERHOT\0")]
    [InlineData("SUPERHOT_Team\nSUPERHOT.")]
    [InlineData("Another Studio\nSUPERHOT")] // names a folder which is not there
    public async Task BrokenAppInfo_ProvesNothing(string appInfo)
    {
        using var w = World(appInfo);

        AssertRefusedAsBefore(await Uninstalled(w));
    }

    [Fact]
    public async Task TamperedProduct_NeverPointsAtAnotherGamesFolder()
    {
        using var w = World("SUPERHOT_Team\nZorbix Quest");
        w.Anchors.Files.AddFile($@"{Studio}\Zorbix Quest\slot.sav");

        var result = await Uninstalled(w);

        Assert.DoesNotContain(InLocalLow(result), f => f.IsSelectable);
        Assert.Null(ScanWorld.At(result, $@"{Studio}\Zorbix Quest"));
        Assert.Null(ScanWorld.At(result, Game));
    }

    [Fact]
    public async Task SharedCompanyFolder_OnlyThisGame_OtherGamesStay()
    {
        using var w = World();
        w.Anchors.Files.AddFile($@"{Studio}\SUPERHOT VR\slot.sav").AddFile($@"{Studio}\Zorbix Quest\slot.sav");

        var result = await Uninstalled(w);

        Assert.Equal([Game], InLocalLow(result).Select(f => ScanWorld.Text(f.Target)), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InstalledProgramDeclaresTheSameFolder_NotProposed()
    {
        using var w = World();
        w.Anchors.Add("demo", "Red Demo", location: @"D:\Red Demo");
        w.Anchors.Files.AddFile(@"D:\Red Demo\Demo_Data\app.info", Encoding.UTF8.GetBytes("SUPERHOT_Team\nSUPERHOT"));

        var result = await Uninstalled(w);

        Assert.DoesNotContain(InLocalLow(result), f => f.IsSelectable);
    }

    [Fact]
    public async Task OtherProgramCarriesTheProductName_S06StillSkips()
    {
        using var w = World();
        w.Anchors.Add("mc", "SUPERHOT MIND CONTROL DELETE", publisher: "SUPERHOT Sp. z.o.o");

        var result = await Uninstalled(w);

        Assert.DoesNotContain(InLocalLow(result), f => f.IsSelectable);
    }

    [Fact]
    public async Task ProductMatchingByAPartOfTheName_NotTicked()
    {
        using var w = World("SUPERHOT_Team\nSUPERHOT VR");
        w.Anchors.Files.AddFile($@"{Studio}\SUPERHOT VR\slot.sav");

        var result = await Uninstalled(w);

        Assert.DoesNotContain(InLocalLow(result), f => f.IsSelectedByDefault);
    }

    [Fact]
    public async Task CompanyNamedAsTheProduct_OnlyTheGameFolder()
    {
        using var w = World("SUPERHOT\nSUPERHOT");
        w.Anchors.Files.AddFile($@"{LocalLow}\SUPERHOT\SUPERHOT\super.hot").AddFile($@"{LocalLow}\SUPERHOT\Zorbix Quest\slot.sav");

        var result = await Uninstalled(w);

        Assert.DoesNotContain(InLocalLow(result), f => ScanWorld.Text(f.Target).Equals($@"{LocalLow}\SUPERHOT", StringComparison.OrdinalIgnoreCase));
        Assert.True(ScanWorld.At(result, $@"{LocalLow}\SUPERHOT\SUPERHOT")!.IsSelectedByDefault);
        Assert.Null(ScanWorld.At(result, $@"{LocalLow}\SUPERHOT\Zorbix Quest"));
    }

    // S1-1: the publisher is the company, so the ordinary second level reaches the folder a program that stays declares
    private const string Kelvor = $@"{LocalLow}\Kelvor Works\Zorbix Quest";

    private static ScanWorld Claimed(string? demoPublisher, bool targetHasAppInfo = true, bool demoDeclares = true)
    {
        var w = new ScanWorld();
        w.Anchors.Contributors.Add(new UnityAppInfoAnchorContributor(
            w.Anchors.System.FileSystem, w.Anchors.Normalizer, new ListLogger<UnityAppInfoAnchorContributor>()));
        w.Anchors.Add("g", "Zorbix Quest", location: @"D:\Zorbix Quest", publisher: "Kelvor Works", traits: ProgramTraits.Game);
        w.Anchors.Add("demo", "Red Demo", location: @"D:\Red Demo", publisher: demoPublisher);
        w.Anchors.Files.AddDirectory(@"D:\Zorbix Quest\Zq_Data").AddFile($@"{Kelvor}\slot.sav")
            .AddDirectory(@"D:\Red Demo\Demo_Data");
        if (demoDeclares)
        {
            w.Anchors.Files.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nZorbix Quest");
        }

        if (targetHasAppInfo)
        {
            w.Anchors.Files.AddFile(@"D:\Zorbix Quest\Zq_Data\app.info", "Kelvor Works\nZorbix Quest");
        }

        return w;
    }

    [Theory]
    [InlineData(null, true, "both")]
    [InlineData("Kelvor Works", true, "both")]
    [InlineData(null, true, "files")]
    [InlineData("Kelvor Works", true, "files")]
    [InlineData(null, true, "saves")]
    [InlineData("Kelvor Works", true, "saves")]
    [InlineData(null, false, "both")]
    public async Task FolderDeclaredByAProgramThatStays_NotProposedByAnyBranch(string? demoPublisher, bool targetHasAppInfo, string providers)
    {
        using var w = Claimed(demoPublisher, targetHasAppInfo);
        var targets = await w.CaptureAsync("g");
        var saves = new GameSaveLeftoverProvider(w.Anchors.System.Environment, w.Anchors.System.FileSystem, w.Anchors.Normalizer,
            new ListLogger<GameSaveLeftoverProvider>());

        var result = providers switch
        {
            "files" => await w.ScanAsync(targets, w.FileProvider),
            "saves" => await w.ScanAsync(targets, saves),
            _ => await w.ScanAsync(targets, w.FileProvider, saves),
        };

        Assert.DoesNotContain(InLocalLow(result), f => f.IsSelectable
            && (ScanWorld.Text(f.Target).StartsWith(Kelvor, StringComparison.OrdinalIgnoreCase) || PlanBuilder.Covers(f)));
    }

    // P-104: PlayerPrefs lie in HKCU\Software\Company\Product - the same claim protects the key
    private const string CompanyKey = @"Software\Kelvor Works";
    private const string ProductKey = CompanyKey + @"\Zorbix Quest";

    private static async Task<ScanResult> RegistryScan(ScanWorld w)
    {
        w.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, ProductKey);
        return await w.ScanAsync(await w.CaptureAsync("g"), w.RegistryProvider);
    }

    private static List<Finding> InSettings(ScanResult result, string subKey) =>
        [.. ScanWorld.All(result).Where(f => f.Target is RegistryKeyTarget k && k.Key.Hive == RegistryHive.CurrentUser
            && (k.Key.PhysicalSubKey.Equals(subKey, StringComparison.OrdinalIgnoreCase)
                || k.Key.PhysicalSubKey.StartsWith(subKey + @"\", StringComparison.OrdinalIgnoreCase)))];

    [Theory]
    [InlineData(null)]
    [InlineData("Kelvor Works")]
    public async Task SettingsKeyDeclaredByAProgramThatStays_NotProposed(string? demoPublisher)
    {
        using var w = Claimed(demoPublisher);

        var result = await RegistryScan(w);

        Assert.Empty(InSettings(result, CompanyKey));
    }

    [Fact]
    public async Task SettingsKeyNotDeclared_Proposed()
    {
        using var w = Claimed("Kelvor Works", demoDeclares: false);

        var result = await RegistryScan(w);

        Assert.NotEmpty(InSettings(result, ProductKey));
    }

    [Fact]
    public async Task CompanyKeySharedWithADeclaredProduct_OnlyTheOwnSubkey()
    {
        using var w = Claimed("Kelvor Works", demoDeclares: false);
        w.Anchors.Files.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nRed Demo");

        var result = await RegistryScan(w);

        Assert.All(InSettings(result, CompanyKey), f => Assert.Equal(ProductKey, ((RegistryKeyTarget)f.Target).Key.PhysicalSubKey, ignoreCase: true));
        Assert.NotEmpty(InSettings(result, ProductKey));
    }

    [Fact]
    public async Task SettingsKey_ForeignDeclarationCannotBeRead_NotTicked()
    {
        using var w = Claimed(null);
        w.Anchors.Files.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");

        var result = await RegistryScan(w);

        var settings = InSettings(result, ProductKey);
        Assert.NotEmpty(settings);
        Assert.All(settings, f => Assert.False(f.IsSelectedByDefault));
    }

    // O-1: whose folder a program that stays writes to is unknown - nothing of LocalLow is ticked
    [Fact]
    public async Task ForeignDeclarationCannotBeRead_NotTicked()
    {
        using var w = Claimed(null);
        w.Anchors.Files.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");

        var result = await Scan(w, await w.CaptureAsync("g"));

        var saves = ScanWorld.At(result, Kelvor);
        Assert.Equal(Confidence.Low, saves!.Confidence);
        Assert.False(saves.IsSelectedByDefault);
    }

    // R1-3: a batch of two games of one company - each gets its own folder; a game not confirmed as removed keeps it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_EachGameItsOwnFolder(bool secondRemoved)
    {
        using var w = World();
        w.Anchors.Add("vr", "Zorbix Quest", location: @"D:\Zorbix Quest", traits: ProgramTraits.Game);
        w.Anchors.Files.AddFile(@"D:\Zorbix Quest\Zq_Data\app.info", "SUPERHOT_Team\nZorbix Quest").AddFile($@"{Studio}\Zorbix Quest\slot.sav");
        var targets = secondRemoved
            ? RemovalTargets.ForBatch([await w.CaptureAsync("g"), await w.CaptureAsync("vr")])
            : await w.CaptureAsync("g");

        var result = await Scan(w, targets);

        string[] expected = secondRemoved ? [Game, $@"{Studio}\Zorbix Quest"] : [Game];
        Assert.Equal(expected, InLocalLow(result).Where(f => f.IsSelectedByDefault).Select(f => ScanWorld.Text(f.Target)).Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
    }

    // F-071 FR-3 (R1-1): a publisher shared with another installed program gives Low at most, unless the game's own app.info proves the folder
    [Theory]
    [InlineData(false, Confidence.Low)]
    [InlineData(true, Confidence.Medium)]
    public async Task CommonPublisher_LowUnlessProven_WithBothProviders(bool hasAppInfo, Confidence expected)
    {
        using var w = Claimed(null, hasAppInfo, demoDeclares: false);
        w.Anchors.Add("other", "Frobnitz", publisher: "Kelvor Works");

        var result = await Scan(w, await w.CaptureAsync("g"));

        var saves = ScanWorld.At(result, Kelvor);
        Assert.Equal((FindingGroup.Saves, expected, expected != Confidence.Low), (saves!.Group, saves.Confidence, saves.IsSelectedByDefault));
    }
}
