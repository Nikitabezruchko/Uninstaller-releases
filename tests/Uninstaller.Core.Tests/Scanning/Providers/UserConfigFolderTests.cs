using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>BUG-036-03 (F-029 FR-1b): the profile of a program in %UserProfile%\.config — user data: shown, never ticked.</summary>
public sealed class UserConfigFolderTests
{
    private const string App = @"C:\Users\alice\AppData\Local\Programs\Joplin";
    private const string Config = @"C:\Users\alice\.config";
    private const string Home = @"C:\Users\alice";

    private static ScanWorld World(params string[] folders)
    {
        var w = new ScanWorld();
        w.Anchors.Add("j", "Joplin 3.7.27", icon: $@"{App}\Joplin.exe,0", publisher: "Laurent Cozic");
        w.Anchors.Files.AddFile($@"{App}\Joplin.exe");
        foreach (var folder in folders)
        {
            w.Anchors.Files.AddFile($@"{Config}\{folder}\database.sqlite");
        }

        return w;
    }

    private static async Task<ScanResult> ResultAsync(ScanWorld w, params string[] additional)
    {
        var targets = await w.CaptureAsync("j", additional);
        w.Anchors.Files.RemoveByAnotherProcess(App);
        return await w.LeftoversAsync(targets);
    }

    [Theory]
    [InlineData("joplin-desktop")]
    [InlineData("Joplin")]
    public async Task TheProfileOfTheProgram_IsShownButNotSelected(string folder)
    {
        using var w = World(folder);

        var found = ScanWorld.At(await ResultAsync(w), $@"{Config}\{folder}");

        Assert.Null(found!.SkipReason);
        Assert.Equal(Confidence.Low, found.Confidence);
        Assert.False(found.IsSelectedByDefault);
        Assert.Contains(found.Evidence, e => e.Kind == EvidenceKind.UserConfigFolder);
    }

    [Theory]
    [InlineData("fish")]
    [InlineData("sentry")]
    [InlineData("joplinx")]
    [InlineData("joplin-server")]
    [InlineData("my-joplin")]
    [InlineData("laurent")]
    [InlineData(@"tools\joplin")] // first level only
    public async Task S06_ForeignAndSharedFolders_AreNotProposed(string folder)
    {
        using var w = World(folder);
        var result = await ResultAsync(w);

        Assert.Null(ScanWorld.At(result, $@"{Config}\{folder}"));
        Assert.Null(ScanWorld.At(result, Config));
    }

    [Theory]
    [InlineData("Joplin")]
    [InlineData("Joplin Desktop")]
    public async Task S06_AnotherInstalledProgramWithTheName_NotProposed(string other)
    {
        using var w = World("joplin-desktop");
        w.Anchors.Add("o", other, @"C:\Program Files\Other");
        w.Anchors.Files.AddDirectory(@"C:\Program Files\Other");

        Assert.False(ScanWorld.At(await ResultAsync(w), $@"{Config}\joplin-desktop")?.IsSelectable ?? false);
    }

    [Theory] // S6-1: the compact name is shorter than 4 — no folder of .config is proven by it
    [InlineData("sam", true)]
    [InlineData("sam-desktop", true)]
    [InlineData("sam", false)]
    [InlineData("sam-desktop", false)]
    public async Task S07_AShortCompactName_ProposesNothing(string folder, bool otherInstalled)
    {
        using var w = new ScanWorld();
        w.Anchors.Add("j", "S.A.M.", icon: $@"{App}\sam.exe,0", publisher: "Zorbix");
        w.Anchors.Files.AddFile($@"{App}\sam.exe").AddFile($@"{Config}\{folder}\data.db");
        if (otherInstalled)
        {
            w.Anchors.Add("o", "SAM", @"C:\Program Files\SAM");
            w.Anchors.Files.AddDirectory(@"C:\Program Files\SAM");
        }

        Assert.Null(ScanWorld.At(await ResultAsync(w), $@"{Config}\{folder}"));
    }

    [Fact] // the programs of the user's machine: the word "desktop" alone does not give the folder away
    public async Task S06_TelegramAndDesktopRuntime_TheProfileCanBeSelected()
    {
        using var w = World("joplin-desktop");
        w.Anchors.Add("t", "Telegram Desktop", @"C:\Program Files\Telegram Desktop", publisher: "Telegram FZ-LLC");
        w.Anchors.Files.AddDirectory(@"C:\Program Files\Telegram Desktop");
        w.Anchors.Add("r", "Microsoft Windows Desktop Runtime - 8.0.11 (x64)", publisher: "Microsoft Corporation");

        var found = ScanWorld.At(await ResultAsync(w), $@"{Config}\joplin-desktop");

        Assert.Null(found!.SkipReason);
        Assert.True(found.IsSelectable);
        Assert.False(found.IsSelectedByDefault);
    }

    [Theory]
    [InlineData("Joplin Server", "Acme")]
    [InlineData("Quillon Desktop", "Lin")]
    public async Task S06_AnotherWordOfTheNeighbourInTheName_IsAConflict(string other, string publisher)
    {
        using var w = World("joplin-desktop");
        w.Anchors.Add("o", other, @"C:\Program Files\Other", publisher: publisher);
        w.Anchors.Files.AddDirectory(@"C:\Program Files\Other");

        Assert.False(ScanWorld.At(await ResultAsync(w), $@"{Config}\joplin-desktop")!.IsSelectable);
    }

    [Theory] // BUG-036-06: "~\.<name>", the full name only
    [InlineData(".joplin", true)]
    [InlineData(".joplin-desktop", false)]
    [InlineData(".joplinx", false)]
    [InlineData("joplin", false)] // without the dot the profile root is not searched
    public async Task ADotFolderOfTheProfile_IsShownButNotSelected(string folder, bool offered)
    {
        using var w = World();
        w.Anchors.Files.AddFile($@"{Home}\{folder}\mcp.json");

        var found = ScanWorld.At(await ResultAsync(w), $@"{Home}\{folder}");

        Assert.Equal(offered, found is not null);
        Assert.False(found?.IsSelectedByDefault ?? false);
    }

    [Theory]
    [InlineData("Joplin", ".joplin")] // the name of another installed program
    [InlineData(null, ".docker")] // credentials and data of many tools
    public async Task S06_AForeignOrSharedDotFolder_IsNotProposed(string? other, string folder)
    {
        using var w = World();
        if (other is null)
        {
            w.Anchors.Add("d", "Docker", icon: $@"{App}\Joplin.exe,0");
        }
        else
        {
            w.Anchors.Add("o", other, @"C:\Program Files\Other");
            w.Anchors.Files.AddDirectory(@"C:\Program Files\Other");
        }

        w.Anchors.Files.AddFile($@"{Home}\{folder}\config.json");
        var targets = await w.CaptureAsync(other is null ? "d" : "j");
        w.Anchors.Files.RemoveByAnotherProcess(App);

        Assert.False(ScanWorld.At(await w.LeftoversAsync(targets), $@"{Home}\{folder}")?.IsSelectable ?? false);
    }

    [Theory] // S14-1: the data of a command-line tool which is not in the list of programs
    [InlineData("Claude", ".claude")]
    [InlineData("Codex", ".codex")]
    [InlineData("Gemini", ".gemini")]
    public async Task S06_TheFolderOfAnAiTool_IsNotProposed(string program, string folder)
    {
        using var w = new ScanWorld();
        w.Anchors.Add("d", program, icon: $@"{App}\Joplin.exe,0");
        w.Anchors.Files.AddFile($@"{App}\Joplin.exe").AddFile($@"{Home}\{folder}\history.jsonl");
        var targets = await w.CaptureAsync("d");
        w.Anchors.Files.RemoveByAnotherProcess(App);

        Assert.Null(ScanWorld.At(await w.LeftoversAsync(targets), $@"{Home}\{folder}"));
    }

    [Fact]
    public async Task S13_ADotLink_IsNotProposed()
    {
        using var w = World();
        w.Anchors.Files.AddFile(@"C:\Users\alice\Documents\notes.md").AddJunction($@"{Home}\.joplin", @"C:\Users\alice\Documents");

        Assert.Null(ScanWorld.At(await ResultAsync(w), $@"{Home}\.joplin"));
    }

    [Theory]
    [InlineData(Config)]
    [InlineData(Config + @"\joplin-desktop")]
    public async Task S13_ALink_IsNotProposedNorEntered(string link)
    {
        using var w = World();
        w.Anchors.Files.AddFile(@"C:\Users\alice\Documents\joplin-desktop\notes.md")
            .AddJunction(link, link == Config ? @"C:\Users\alice\Documents" : @"C:\Users\alice\Documents\joplin-desktop");

        var result = await ResultAsync(w);

        Assert.Null(ScanWorld.At(result, Config + @"\joplin-desktop"));
    }
}
