using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>BUG-029-01 (F-029 FR-1a): the updater cache folder of an Electron program — declared by resources\app-update.yml or, when
/// there is no such file, named exactly "&lt;full program name&gt;-updater"; both read BEFORE the uninstall.</summary>
public sealed class ElectronUpdaterCacheTests
{
    private const string App = @"C:\Program Files\Zorbix";
    private const string Other = @"C:\Program Files\Quillon";
    private const string Local = @"C:\Users\alice\AppData\Local";
    private const string Cache = Local + @"\zorbix-updater";

    private static ScanWorld World(string? declared = "zorbix-updater", string cache = "zorbix-updater", bool electron = true,
        string name = "Zorbix", string app = App)
    {
        var w = new ScanWorld();
        w.Anchors.Contributors.Add(new ElectronUpdaterAnchorContributor(w.Anchors.Files, w.Anchors.Normalizer, new ListLogger<ElectronUpdaterAnchorContributor>()));
        // No InstallLocation: electron-builder writes only DisplayIcon and UninstallString.
        w.Anchors.Add("z", name, icon: $@"{app}\Zorbix.exe,0", publisher: "Zorbix");
        w.Anchors.Files.AddFile($@"{app}\Zorbix.exe").AddFile($@"{Local}\{cache}\installer.exe");
        if (electron)
        {
            w.Anchors.Files.AddFile($@"{app}\resources\app.asar");
        }

        if (declared is not null)
        {
            w.Anchors.Files.AddFile($@"{app}\resources\app-update.yml", $"provider: generic\r\nupdaterCacheDirName: {declared}\r\n");
        }

        return w;
    }

    private static void OtherProgram(ScanWorld w, string name = "Quillon", string? yml = null, string? publisher = null)
    {
        w.Anchors.Add("q", name, Other, publisher: publisher);
        w.Anchors.Files.AddDirectory(Other);
        if (yml is not null)
        {
            w.Anchors.Files.AddFile($@"{Other}\resources\app-update.yml", yml);
        }
    }

    /// <summary>The program in a folder named after it, so that the install root is fully trusted.</summary>
    private static ScanWorld Named(string name, string cache, string? declared = null, bool electron = true) =>
        World(declared, cache, electron, name, $@"C:\Program Files\{name}");

    private static Task<ScanResult> ResultAsync(ScanWorld w, params string[] additional) => ResultFromAsync(w, App, additional);

    private static async Task<ScanResult> ResultFromAsync(ScanWorld w, string app, params string[] additional)
    {
        var targets = await w.CaptureAsync("z", additional);
        w.Anchors.Files.RemoveByAnotherProcess(app);
        return await w.LeftoversAsync(targets);
    }

    private static async Task<Finding?> ScanAsync(ScanWorld w, string folder = Cache) => ScanWorld.At(await ResultAsync(w), folder);

    private static bool Proven(ScanResult result) => ScanWorld.All(result).Any(f => f.Evidence.Any(e =>
        e.Kind is EvidenceKind.ElectronUpdaterCache or EvidenceKind.ElectronUpdaterByName));

    private static void AssertSelected(Finding? found, EvidenceKind kind)
    {
        Assert.Equal(Confidence.Medium, found!.Confidence);
        Assert.True(found.IsSelectedByDefault);
        Assert.Contains(found.Evidence, e => e.Kind == kind);
    }

    [Fact]
    public async Task DeclaredCache_IsMediumAndSelected()
    {
        using var w = World();
        AssertSelected(await ScanAsync(w), EvidenceKind.ElectronUpdaterCache);
    }

    [Fact]
    public async Task NoUpdateFile_TheFullNameWithUpdaterSuffix_IsMediumAndSelected()
    {
        using var w = World(declared: null, cache: "Zorbix-Updater");
        w.Anchors.Files.AddFile($@"{Local}\zorbix-updater\pending\next.exe");

        AssertSelected(await ScanAsync(w), EvidenceKind.ElectronUpdaterByName);
    }

    [Fact]
    public async Task OtherProgramWithoutAnUpdateFile_DoesNotCancelTheProof()
    {
        using var w = World(declared: null);
        OtherProgram(w);
        AssertSelected(await ScanAsync(w), EvidenceKind.ElectronUpdaterByName);
    }

    [Theory]
    [InlineData(null, "zorbix-updater", false, "Zorbix")] // not an Electron program
    [InlineData("other-updater", "zorbix-updater", true, "Zorbix")] // it declares another folder
    [InlineData("zorbix-updater # comment", "zorbix-updater", true, "Zorbix")] // its own declaration is unknown
    [InlineData(null, "viewer-updater", true, "Zorbix Viewer")] // without the publisher word: not the full name
    [InlineData(null, "zorbix-updater", true, "Zorbix Viewer")] // one word of the name
    [InlineData(null, "setup-updater", true, "Setup")] // a generic name
    [InlineData(null, "zrx-updater", true, "Zrx")] // a short name
    public async Task ByName_NothingElseIsAccepted(string? declared, string cache, bool electron, string name)
    {
        using var w = Named(name, cache, declared, electron);
        Assert.False(Proven(await ResultFromAsync(w, $@"C:\Program Files\{name}")));
    }

    [Theory]
    [InlineData("Zorbix Viewer")]
    [InlineData("OBS Studio")]
    public async Task ByName_Control_TheFullNameOfTheSameSetupIsProven(string name)
    {
        using var w = Named(name, name + "-updater");
        Assert.True(Proven(await ResultFromAsync(w, $@"C:\Program Files\{name}")));
    }

    [Fact]
    public async Task S06_TheTargetRootIsNotFullyTrusted_NotProven()
    {
        using var w = World(declared: null, cache: "Zorbix Viewer-updater", name: "Zorbix Viewer"); // folder "Zorbix" only
        Assert.False(Proven(await ResultAsync(w)));
    }

    [Theory]
    [InlineData("google-updater", "google-updater")] // another name: nothing to do with the program
    [InlineData("electron-app-updater", "electron-app-updater")]
    [InlineData(@"..\Roaming\zorbix-updater", @"..\Roaming\zorbix-updater")]
    [InlineData(@"zorbix\zorbix-updater", @"zorbix\zorbix-updater")]
    [InlineData("%TEMP%", "zorbix-updater")]
    [InlineData("zorbix", "zorbix")] // not an updater folder
    public async Task UntrustedValue_ProvesNothing(string declared, string cache)
    {
        using var w = World(declared);
        w.Anchors.Files.AddFile(System.IO.Path.GetFullPath($@"{Local}\{cache}\installer.exe")); // the folder such a path would reach

        Assert.False(Proven(await ResultAsync(w)));
    }

    [Theory]
    [InlineData("zorbix-updater")]
    [InlineData(null)]
    public async Task S06_AnotherInstalledProgramDeclaresTheSameFolder_NotProven(string? own)
    {
        using var w = World(own);
        OtherProgram(w, yml: "updaterCacheDirName: ZORBIX-updater\n");

        var result = await ResultAsync(w);

        Assert.False(Proven(result));
        Assert.False(ScanWorld.At(result, Cache)!.IsSelectedByDefault);
    }

    [Theory]
    [InlineData("zorbix-updater", "updaterCacheDirName: zorbix-updater # ours\n")]
    [InlineData("zorbix-updater", "  updaterCacheDirName: zorbix-updater\n")]
    [InlineData("zorbix-updater", "\"updaterCacheDirName\": zorbix-updater\n")]
    [InlineData("zorbix-updater", "updaterCacheDirName: a-updater\nupdaterCacheDirName: b-updater\n")]
    [InlineData(null, "u\0p\0d\0")]
    public async Task S06_UpdateFileOfAnotherProgramCannotBeUnderstood_NotProven(string? own, string yml)
    {
        using var w = World(own);
        OtherProgram(w, yml: yml);
        Assert.False(Proven(await ResultAsync(w)));
    }

    [Theory]
    [InlineData("zorbix-updater")]
    [InlineData(null)]
    public async Task S06_UpdateFileOfAnotherProgramIsDenied_NotProven(string? own)
    {
        using var w = World(own);
        OtherProgram(w, yml: "updaterCacheDirName: quillon-updater\n");
        w.Anchors.Files.DenyAccess($@"{Other}\resources\app-update.yml");

        Assert.False(Proven(await ResultAsync(w)));
    }

    [Theory]
    [InlineData("zorbix-updater")]
    [InlineData(null)]
    public async Task S06_AnotherTargetDeclaresTheFolder_NotProven(string? own)
    {
        using var w = World(own);
        OtherProgram(w, yml: "updaterCacheDirName: zorbix-updater\n");

        Assert.False(Proven(await ResultAsync(w, "q")));
    }

    [Theory]
    [InlineData("OBS Studio", null)] // the same name
    [InlineData("OBS-Studio", null)] // another separator
    [InlineData("OBSStudio 2.1.0", null)]
    [InlineData("OBS Studio Updater", null)] // the folder is the full name of that program
    [InlineData("OBS-Studio", "OBS Studio-updater")] // the declared branch shares the check
    [InlineData("OBS Studio Updater", "OBS Studio-updater")]
    public async Task S06_AnotherProgramNamedAsTheTargetOrTheFolder_NotProven(string other, string? declared)
    {
        const string app = @"C:\Program Files\OBS Studio";
        using var w = Named("OBS Studio", declared ?? "OBS Studio-updater", declared);
        OtherProgram(w, name: other);

        Assert.False(Proven(await ResultFromAsync(w, app)));
    }

    [Fact]
    public async Task Declared_Control_TheSameSetupWithoutTheOtherProgramIsProven()
    {
        using var w = Named("OBS Studio", "OBS Studio-updater", "OBS Studio-updater");
        AssertSelected(ScanWorld.At(await ResultFromAsync(w, @"C:\Program Files\OBS Studio"), Local + @"\OBS Studio-updater"),
            EvidenceKind.ElectronUpdaterCache);
    }

    [Fact]
    public async Task S06_AnotherTargetDeclaredTheFolderAndItsFilesAreGone_NotProven()
    {
        using var w = World(declared: null);
        OtherProgram(w, yml: "updaterCacheDirName: zorbix-updater\n");
        var targets = await w.CaptureAsync("z", "q");
        w.Anchors.Files.RemoveByAnotherProcess(App);
        w.Anchors.Files.RemoveByAnotherProcess(Other);

        Assert.False(Proven(await w.LeftoversAsync(targets)));
    }

    private const string Joplin = Local + @"\Programs\Joplin";
    private const string JoplinCache = Local + @"\@joplinapp-desktop-updater";

    private static ScanWorld JoplinWorld(string declared = "@joplinapp-desktop-updater")
    {
        var w = World(declared: null, cache: "unrelated", name: "Joplin 3.7.27", app: Joplin);
        w.Anchors.Files.AddFile($@"{Joplin}\resources\app-update.yml", $"provider: github\nupdaterCacheDirName: '{declared}'\npublisherName:\n  - Joplin\n")
            .AddFile(JoplinCache + @"\installer.exe");
        return w;
    }

    [Fact] // BUG-036-03: an npm scope gives "@<scope><name>-updater"
    public async Task DeclaredScopedCache_IsMediumAndSelected()
    {
        using var w = JoplinWorld();
        AssertSelected(ScanWorld.At(await ResultFromAsync(w, Joplin), JoplinCache), EvidenceKind.ElectronUpdaterCache);
    }

    [Theory]
    [InlineData("@otherapp-desktop-updater")]
    [InlineData("@appjoplin-desktop-updater")]
    [InlineData("@@joplin-updater")]
    [InlineData(@"@..\joplin-updater")]
    public async Task S06_ScopedValueNotOfTheProgram_ProvesNothing(string declared)
    {
        using var w = JoplinWorld(declared);
        w.Anchors.Files.AddFile(System.IO.Path.GetFullPath($@"{Local}\{declared}\installer.exe"));

        Assert.False(Proven(await ResultFromAsync(w, Joplin)));
    }

    [Theory]
    [InlineData("Joplinapp", null)] // its full name starts the folder name too
    [InlineData("Acme Joplin App", null)] // S6-2: so does its name without the publisher
    [InlineData("Quillon", "updaterCacheDirName: '@joplinapp-desktop-updater'\n")]
    public async Task S06_ScopedFolderAnotherProgramMayUse_NotProven(string other, string? yml)
    {
        using var w = JoplinWorld();
        OtherProgram(w, other, yml, publisher: "Acme");

        Assert.False(Proven(await ResultFromAsync(w, Joplin)));
    }

    [Fact] // the programs of the user's machine: the word "desktop" alone does not give the folder away
    public async Task S06_TelegramAndDesktopRuntime_TheScopedCacheIsStillSelected()
    {
        using var w = JoplinWorld();
        OtherProgram(w, "Telegram Desktop", publisher: "Telegram FZ-LLC");
        w.Anchors.Add("r", "Microsoft Windows Desktop Runtime - 8.0.11 (x64)", publisher: "Microsoft Corporation");

        var found = ScanWorld.At(await ResultFromAsync(w, Joplin), JoplinCache);

        Assert.Null(found!.SkipReason);
        AssertSelected(found, EvidenceKind.ElectronUpdaterCache);
    }

    [Theory] // S7-1, O-9: another word of the neighbour (name or publisher, any length) is inside the folder name
    [InlineData("Joplin Desktop", "Acme")]
    [InlineData("Joplin Server", "Acme")]
    [InlineData("Quillon Desktop", "Lin")]
    [InlineData("App Desktop Pli", "Acme")]
    public async Task S06_AnotherWordOfTheNeighbourInTheName_TheScopedCacheCannotBeSelected(string other, string publisher)
    {
        using var w = JoplinWorld();
        OtherProgram(w, other, publisher: publisher);

        var found = ScanWorld.At(await ResultFromAsync(w, Joplin), JoplinCache);

        Assert.False(found?.IsSelectable ?? false);
    }

    [Fact] // R7-3: a neighbour declares the same folder, so there is no own evidence and no exception
    public async Task S06_DeclaredByANeighbourWithDesktop_StaysAConflict()
    {
        using var w = JoplinWorld("@joplin-desktop-updater");
        w.Anchors.Files.AddFile(Local + @"\@joplin-desktop-updater\installer.exe");
        OtherProgram(w, "Quillon Desktop", "updaterCacheDirName: '@joplin-desktop-updater'\n");

        var found = ScanWorld.At(await ResultFromAsync(w, Joplin), Local + @"\@joplin-desktop-updater");

        Assert.False(found?.IsSelectable ?? false);
    }

    [Fact] // R7-2: any other folder of AppData keeps the conflict made of "desktop"
    public async Task S06_AnOrdinaryFolderSharingTheWordDesktop_StaysAConflict()
    {
        using var w = JoplinWorld();
        w.Anchors.Files.AddFile(Local + @"\joplin-desktop\data.bin");
        OtherProgram(w, "GitHub Desktop");

        Assert.False(ScanWorld.At(await ResultFromAsync(w, Joplin), Local + @"\joplin-desktop")!.IsSelectable);
    }

    [Theory] // S9-1: the target itself is tied to the folder by "desktop" only, no more than the neighbour
    [InlineData("desktop-updater", false)]
    [InlineData("desktop-app-updater", false)]
    [InlineData("quillon-desktop-updater", true)]
    public async Task S06_TheTargetNeedsAWordOfItsOwnInTheName(string folder, bool selected)
    {
        using var w = Named("Quillon Desktop", folder, folder);
        w.Anchors.Add("t", "Telegram Desktop", publisher: "Telegram FZ-LLC");

        var found = ScanWorld.At(await ResultFromAsync(w, @"C:\Program Files\Quillon Desktop"), Local + @"\" + folder);

        Assert.Equal(selected, found!.IsSelectedByDefault);
        Assert.Equal(selected, found.IsSelectable);
    }

    [Fact] // before the fix such a neighbour was "unknown" and cancelled every updater folder
    public async Task OtherProgramWithAScopedDeclaration_DoesNotCancelTheProof()
    {
        using var w = World();
        OtherProgram(w, yml: "updaterCacheDirName: '@quillonapp-desktop-updater'\n");

        AssertSelected(await ScanAsync(w), EvidenceKind.ElectronUpdaterCache);
    }

    [Fact]
    public async Task S05_AnotherProgramInstalledInsideTheFolder_NotProven()
    {
        using var w = World(declared: null);
        w.Anchors.Add("q", "Quillon", $@"{Cache}\Quillon");
        w.Anchors.Files.AddFile($@"{Cache}\Quillon\q.exe");

        Assert.False(Proven(await ResultAsync(w)));
    }

    [Fact]
    public async Task S13_TheFolderIsALink_NotProven()
    {
        using var w = World(declared: null, cache: "unrelated");
        w.Anchors.Files.AddFile(@"C:\Users\alice\Documents\installer.exe").AddJunction(Cache, @"C:\Users\alice\Documents");

        Assert.False(Proven(await ResultAsync(w)));
    }

    [Fact]
    public async Task S06_AnotherProgramWithTheSameWord_StaysAConflict()
    {
        using var w = World();
        w.Anchors.Add("ide", "Zorbix IDE", @"C:\Program Files\Zorbix IDE");

        var found = await ScanAsync(w);

        Assert.NotNull(found!.SkipReason);
    }
}
