using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>BUG-036-01 (F-036 FR-3a): the native uninstaller removed the ProgID and left the extension pointing at it; the chain
/// extension -> ProgID -> own exe was captured BEFORE the uninstall.</summary>
public sealed class DanglingAssociationTests
{
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView V64 = RegistryView.Registry64;
    private const string App = @"C:\Program Files\Zorbix";
    private const string Exe = App + @"\Zorbix.exe";
    private const string Classes = @"SOFTWARE\Classes";
    private const string ProgId = "Zorbix Canvas";

    private static ScanWorld World(string command = "\"" + Exe + "\" \"%1\"", string progId = ProgId)
    {
        var w = new ScanWorld();
        var registry = w.Anchors.System.Registry;
        w.Anchors.Contributors.Add(new AssociationAnchorContributor(registry, w.Anchors.Files, w.Anchors.Normalizer,
            new ListLogger<AssociationAnchorContributor>()));
        w.Anchors.Add("z", "Zorbix", icon: Exe + ",0", publisher: "Zorbix");
        w.Anchors.Files.AddFile(Exe).AddFile(@"C:\Other\other.exe");
        registry.AddValue(Lm, V64, $@"{Classes}\{progId}\shell\open\command", string.Empty, RegistryValue.String(command))
            .AddValue(Lm, V64, $@"{Classes}\.canvas", string.Empty, RegistryValue.String(progId))
            .AddKey(Lm, V64, $@"{Classes}\.canvas\OpenWithProgids");
        return w;
    }

    private static async Task<List<Finding>> ScanAsync(ScanWorld w, Action<FakeRegistry>? uninstall = null, string progId = ProgId)
    {
        var targets = await w.CaptureAsync("z");
        w.Anchors.Files.RemoveByAnotherProcess(App);
        w.Anchors.System.Registry.RemoveKeyByAnotherProcess(Lm, V64, $@"{Classes}\{progId}");
        uninstall?.Invoke(w.Anchors.System.Registry);
        var provider = new AssociationLeftoverProvider(w.Anchors.System.Registry, w.Anchors.Files, w.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());
        return [.. ScanWorld.All(await w.ScanAsync(targets, provider)).Where(f => f.Group == FindingGroup.Associations)];
    }

    [Fact]
    public async Task DeadProgIdOfTheProgram_OnlyTheDefaultValueIsReset()
    {
        using var w = World();

        var found = Assert.Single(await ScanAsync(w));

        var reset = Assert.IsType<AssociationResetTarget>(found.Target);
        Assert.Equal(($@"{Classes}\.canvas", ProgId), (reset.ExtensionKey.PhysicalSubKey, reset.ProgId));
        Assert.Contains(found.Evidence, e => e.Data.ContainsKey(EvidenceDataKeys.RemovedProgId)); // the removal re-check depends on it
        Assert.Equal(Confidence.High, found.Confidence);
        Assert.True(found.IsSelectedByDefault);
    }

    /// <summary>BUG-036-02: electron-builder (NSIS) writes the command without quotes, although the path has a space.</summary>
    [Theory]
    [InlineData(Exe + " \"%1\"")]
    [InlineData(Exe + " %1")]
    public async Task UnquotedCommandOfTheInstaller_IsUnderstood(string command)
    {
        using var w = World(command);

        var found = Assert.Single(await ScanAsync(w));

        Assert.True(found.IsSelectedByDefault);
        Assert.IsType<AssociationResetTarget>(found.Target);
    }

    [Theory]
    [InlineData(@"C:\Program.exe")] // Windows would start this one
    [InlineData(@"C:\Program")]
    public async Task UnquotedCommand_AShorterReadingExists_NotOffered(string other)
    {
        using var w = World(Exe + " \"%1\"");
        w.Anchors.Files.AddFile(other);
        Assert.Empty(await ScanAsync(w));
    }

    [Fact]
    public async Task UnquotedCommand_TheShorterReadingCannotBeExamined_NotOffered()
    {
        using var w = World(Exe + " \"%1\"");
        w.Anchors.Files.InjectFault(FakeFileSystemOperation.GetEntry, @"C:\Program", IoErrorKind.AccessDenied, times: 100);
        Assert.Empty(await ScanAsync(w));
    }

    [Theory]
    [InlineData(Exe + @" C:\Other\other.exe")] // a second executable
    [InlineData(@"C:\Other\run " + Exe + " %1")] // the program's exe is only an argument
    [InlineData(@"C:\Other\run.cmd " + Exe + " %1")]
    [InlineData(@"C:\Other\host /open " + Exe + " %1")]
    [InlineData(App + @"\Zorbix.exe,1")]
    [InlineData(@"C:\Other Tools\..\Program Files\Zorbix\Zorbix.exe %1")] // Windows cuts the text as written, not the resolved path
    [InlineData(App + @"\a.exe.old\b.exe %1")] // more than one ".exe"
    public async Task UnquotedCommand_Ambiguous_NotOffered(string command)
    {
        using var w = World(command);
        w.Anchors.Files.AddFile(@"C:\Other\run.cmd").AddFile(App + @"\a.exe.old\b.exe").AddDirectory(@"C:\Other Tools");
        Assert.Empty(await ScanAsync(w));
    }

    /// <summary>Each line is refused by ONE check of the reading only; the last two have a part before a space that is no path
    /// at all (review R5-1) — "cannot tell", never an exception that loses every association.</summary>
    [Theory]
    [InlineData(@"C:\My Dir\a.exe C:\b\c.exe")] // a second ".exe" in the arguments
    [InlineData(@"C:\My Dir\host /open app.exe")] // a switch
    [InlineData(@"C:\My Dir\run.cmd app.exe")] // a script
    [InlineData(@"C:\My Dir\tool D:\x\app.exe")] // a second drive
    [InlineData(@"C:\a\. b\x.exe %1")]
    [InlineData(@"\\my server\share\x.exe %1")]
    public void UnquotedCommand_NotRead(string command)
    {
        using var w = new ScanWorld();

        Assert.Null(StartupLocations.ParseCommand(RegistryValue.String(command), w.Anchors.Normalizer, w.Anchors.Files));
    }

    /// <summary>F-036 FR-1/FR-3: the ProgID is still there — the ordinary search reads the same command.</summary>
    [Fact]
    public async Task UnquotedCommand_ProgIdStillThere_TreeAndResetOffered()
    {
        using var w = World(Exe + " \"%1\"");
        var targets = await w.CaptureAsync("z");
        var provider = new AssociationLeftoverProvider(w.Anchors.System.Registry, w.Anchors.Files, w.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());

        var found = ScanWorld.All(await w.ScanAsync(targets, provider)).Where(f => f.Group == FindingGroup.Associations).ToList();

        Assert.Contains(found, f => f.Target is RegistryKeyTarget);
        Assert.Contains(found, f => f.Target is AssociationResetTarget);
    }

    [Theory]
    [InlineData("Markdown")]
    [InlineData("PDF")]
    public async Task S16_UnquotedCommand_ProgIdNameNotOfTheProgram_StaysUntouched(string progId)
    {
        using var w = World(Exe + " \"%1\"", progId);
        Assert.Empty(await ScanAsync(w, progId: progId));
    }

    [Fact]
    public async Task S16_ProgIdStillThereOrBackInTheOtherScope_NotOffered()
    {
        using var w = World();
        Assert.Empty(await ScanAsync(w, r => r.AddKey(Cu, V64, $@"Software\Classes\{ProgId}")));
    }

    [Fact]
    public async Task S16_TheValueWasReassigned_NotOffered()
    {
        using var w = World();
        Assert.Empty(await ScanAsync(w, r => r.RemoveKeyByAnotherProcess(Lm, V64, $@"{Classes}\.canvas")
            .AddValue(Lm, V64, $@"{Classes}\.canvas", string.Empty, RegistryValue.String("Other.Canvas"))));
    }

    [Fact]
    public async Task S16_TheUserHasItsOwnHandlerInTheOtherScope_NotOffered()
    {
        using var w = World();
        Assert.Empty(await ScanAsync(w, r => r.AddValue(Cu, V64, @"Software\Classes\.canvas", string.Empty, RegistryValue.String("Other.Canvas"))));
    }

    [Fact]
    public async Task S01_TheChainRanAForeignExe_NotOffered()
    {
        using var w = World("\"C:\\Other\\other.exe\" \"%1\"");
        Assert.Empty(await ScanAsync(w));
    }

    [Fact]
    public async Task S16_GenericProgIdName_StaysUntouched()
    {
        using var w = World(progId: "Markdown");
        Assert.Empty(await ScanAsync(w, progId: "Markdown"));
    }

    [Fact]
    public async Task WithoutTheCaptureBeforeTheUninstall_NothingIsGuessedFromTheName()
    {
        using var w = World();
        w.Anchors.Contributors.Clear();
        Assert.Empty(await ScanAsync(w));
    }
}
