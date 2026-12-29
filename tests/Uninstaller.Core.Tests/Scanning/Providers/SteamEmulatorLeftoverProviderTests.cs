using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-072 through the contributor (before the uninstall), the index and the scanner with the real guard, on fakes (S-17).</summary>
public sealed class SteamEmulatorLeftoverProviderTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";
    private const string Goldberg = Roaming + @"\Goldberg SteamEmu Saves";
    private const string GameRoot = @"C:\Program Files\Game X";

    private static ScanWorld World()
    {
        var w = new ScanWorld();
        w.Anchors.Contributors.Add(new SteamAppIdAnchorContributor(w.Anchors.Files, w.Anchors.Normalizer, new ListLogger<SteamAppIdAnchorContributor>()));
        return w;
    }

    private static SteamEmulatorLeftoverProvider Provider(ScanWorld w) =>
        new(w.Anchors.System.Environment, w.Anchors.System.FileSystem, w.Anchors.Normalizer, new ListLogger<SteamEmulatorLeftoverProvider>());

    private static void Game(ScanWorld w, string appId = "1245620\r\n", string id = "g", string name = "Game X", string? location = GameRoot)
    {
        w.Anchors.Add(id, name, location: location);
        if (location is not null)
        {
            w.Anchors.Files.AddDirectory(location).AddFile($@"{location}\steam_appid.txt", appId);
        }
    }

    private static async Task<ScanResult> ScanAfterUninstallAsync(ScanWorld w, string primary, params string[] additional)
    {
        var targets = await w.CaptureAsync(primary, additional); // anchors are taken BEFORE the uninstall
        w.Anchors.Remove(primary);
        foreach (var other in additional)
        {
            w.Anchors.Remove(other);
        }

        return await w.ScanAsync(targets, Provider(w));
    }

    [Fact]
    public async Task AC01_AC02_AC06_AnchorTakenBeforeUninstall_OnlyTheAppIdFolder_SavesMediumTicked()
    {
        using var w = World();
        Game(w);
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620").AddDirectory($@"{Goldberg}\999").AddDirectory($@"{Roaming}\CODEX\999")
            .AddDirectory($@"C:\ProgramData\Steam\CODEX\555").AddDirectory($@"C:\ProgramData\Steam\CODEX\1245620");
        var reads = new List<string>();
        w.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.ReadAllBytes)
            {
                lock (reads)
                {
                    reads.Add(path);
                }
            }
        };

        var result = await ScanAfterUninstallAsync(w, "g");

        Assert.Equal(
            [$@"C:\ProgramData\Steam\CODEX\1245620", $@"{Goldberg}\1245620"],
            result.Findings.Select(f => ScanWorld.Text(f.Target)).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(result.Findings, f =>
        {
            Assert.Equal(FindingGroup.Saves, f.Group);
            Assert.Equal(Confidence.Medium, f.Confidence);
            Assert.True(f.IsSelectedByDefault); // P-100
            Assert.Equal("g", f.Owner!.Program.Value);
        });
        Assert.Single(reads, p => p.EndsWith("steam_appid.txt", StringComparison.OrdinalIgnoreCase)); // read once, at capture (the scan reads no target file)
    }

    [Theory]
    [InlineData("480")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("12ab")]
    [InlineData("")]
    [InlineData("99999999999")]
    [InlineData("1245620 1245621")]
    public async Task AC03_InvalidOrSharedTestAppId_NoAnchorNoFindings(string content)
    {
        using var w = World();
        Game(w, content);
        w.Anchors.Files.AddDirectory($@"{Goldberg}\480").AddDirectory($@"{Goldberg}\1245620").AddDirectory($@"{Goldberg}\12");

        var result = await ScanAfterUninstallAsync(w, "g");

        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AC03_BigFile_NoAnchor()
    {
        using var w = World();
        Game(w, new string('1', 10 * 1024));
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1111111111");

        Assert.Empty((await ScanAfterUninstallAsync(w, "g")).Findings);
    }

    [Fact]
    public async Task AC04_SameAppIdInAnotherInstalledProgram_NotUsed()
    {
        using var w = World();
        Game(w);
        Game(w, id: "o", name: "Other Game", location: @"C:\Program Files\Other Game");
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620");

        var result = await ScanAfterUninstallAsync(w, "g");

        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AC05_ReducedTrustRoot_FileIsNotRead_NoAnchor()
    {
        using var w = World();
        Game(w, location: @"D:\Games");
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620");
        var reads = 0;
        w.Anchors.Files.OnOperation = (op, _) => reads += op == FakeFileSystemOperation.ReadAllBytes ? 1 : 0;

        var result = await ScanAfterUninstallAsync(w, "g");

        Assert.Empty(result.Findings);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task R13_OtherProgramWithAppIdOnlyInSteamSettings_AlsoProtectsTheFolder()
    {
        using var w = World();
        Game(w);
        w.Anchors.Add("o", "Other Game", location: @"C:\Program Files\Other Game");
        w.Anchors.Files.AddDirectory(@"C:\Program Files\Other Game").AddFile(@"C:\Program Files\Other Game\steam_settings\steam_appid.txt", "1245620");
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620");

        Assert.Empty((await ScanAfterUninstallAsync(w, "g")).Findings);
    }

    [Fact]
    public async Task R12_IconInSubfolderOfSharedRoot_FileIsNotRead()
    {
        using var w = World();
        w.Anchors.Add("g", "Game X", location: @"D:\Games", icon: @"D:\Games\Other\x.exe");
        w.Anchors.Files.AddDirectory(@"D:\Games").AddFile(@"D:\Games\steam_appid.txt", "1245620");
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620");
        var reads = 0;
        w.Anchors.Files.OnOperation = (op, _) => reads += op == FakeFileSystemOperation.ReadAllBytes ? 1 : 0;

        Assert.Empty((await ScanAfterUninstallAsync(w, "g")).Findings);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task AC07_S13_JunctionInsteadOfFolder_LinkItselfSizeZeroNothingEntered()
    {
        using var w = World();
        Game(w);
        w.Anchors.Files.AddFile(@"C:\Windows\System32\kernel32.dll").AddDirectory($@"{Roaming}\CODEX").AddJunction($@"{Roaming}\CODEX\1245620", @"C:\Windows");
        var listed = new List<string>();
        w.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        var result = await ScanAfterUninstallAsync(w, "g");

        var link = Assert.Single(result.Findings);
        Assert.Equal(0, link.SizeBytes);
        Assert.DoesNotContain(listed, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC07_SharedFolderItselfIsALink_NotLookedInto()
    {
        using var w = World();
        Game(w);
        w.Anchors.Files.AddDirectory(@"C:\Windows\1245620").AddJunction($@"{Roaming}\CODEX", @"C:\Windows");

        Assert.Empty((await ScanAfterUninstallAsync(w, "g")).Findings);
    }

    [Fact]
    public async Task AC08_ReadOnly_OnlyTheListOfFr2_CancelledTokenStops()
    {
        using var w = World();
        Game(w);
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620").AddDirectory($@"{Roaming}\Other\1245620");
        var targets = await w.CaptureAsync("g");
        var visited = new List<string>();
        w.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op is FakeFileSystemOperation.GetEntry or FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (visited)
                {
                    visited.Add(path);
                }
            }
        };
        var index = await w.Anchors.IndexAsync(targets);
        visited.Clear();
        var context = new ScanContext(targets, targets.All, index, w.Anchors.Snapshot(), w.Anchors.Settings.Current);

        var found = await Provider(w).ScanAsync(context, TestContext.Current.CancellationToken);

        Assert.Single(found);
        Assert.DoesNotContain(visited, p => p.Contains(@"\Other", StringComparison.OrdinalIgnoreCase));
        Assert.True(w.Anchors.System.Mutations.IsEmpty);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(w).ScanAsync(context, cts.Token));
    }

    [Fact]
    public async Task AC09_AdditionalTarget_OwnerIsTheTargetOfTheAnchor_NotTicked()
    {
        using var w = World();
        Game(w);
        Game(w, "777\r\n", id: "a", name: "Game X Launcher", location: @"C:\Program Files\Game X Launcher");
        w.Anchors.Files.AddDirectory($@"{Goldberg}\1245620").AddDirectory($@"{Goldberg}\777");

        var result = await ScanAfterUninstallAsync(w, "g", "a");

        Assert.Equal(2, result.Findings.Length);
        Assert.Equal("g", result.Findings.Single(f => ScanWorld.Text(f.Target).EndsWith("1245620", StringComparison.Ordinal)).Owner!.Program.Value);
        var extra = result.Findings.Single(f => ScanWorld.Text(f.Target).EndsWith("777", StringComparison.Ordinal));
        Assert.Equal("a", extra.Owner!.Program.Value);
        Assert.False(extra.IsSelectedByDefault);
    }

    [Theory]
    [InlineData("1245620", true)]
    [InlineData("  1245620\r\n", true)]
    [InlineData("2147483647", true)]
    [InlineData("2147483648", false)]
    [InlineData("+5", false)]
    [InlineData("1 2", false)]
    public void Parse_AcceptsOnlyAPositiveDecimalInteger(string text, bool valid)
    {
        Assert.Equal(valid, SteamAppId.TryParse(System.Text.Encoding.UTF8.GetBytes(text), out _));
    }
}
