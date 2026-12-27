using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-036 through the scanner on fakes (S-17): ProgID / scheme trees, resets of extensions and own command values.</summary>
public sealed class AssociationLeftoverProviderTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryView V64 = RegistryView.Registry64;
    private const string Root = @"C:\Program Files\Viewer";
    private const string Exe = Root + @"\viewer.exe";
    private const string CuClasses = @"Software\Classes";
    private const string LmClasses = @"SOFTWARE\Classes";
    private static readonly string Open = $"\"{Exe}\" \"%1\"";

    private static ScanWorld NewWorld()
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(Exe);
        world.Anchors.Add("v", "Viewer", Root, icon: Exe);
        return world;
    }

    private static AssociationLeftoverProvider Provider(ScanWorld world, IRegistry? registry = null) =>
        new(registry ?? world.Anchors.System.Registry, world.Anchors.System.FileSystem, world.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());

    private static void ProgId(FakeRegistry registry, RegistryHive hive, string container, string name, string command)
    {
        registry.AddValue(hive, V64, $@"{container}\{name}\shell\open\command", string.Empty, RegistryValue.String(command));
    }

    private static List<string> Rows(ScanResult result, FindingGroup group = FindingGroup.Associations) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => (f.Target switch
        {
            RegistryKeyTarget k => $@"K:{k.Key.Hive}\{k.Key.PhysicalSubKey}",
            RegistryValueTarget v => $@"V:{v.Key.Hive}\{v.Key.PhysicalSubKey}|{v.ValueName}",
            AssociationResetTarget r => $@"R:{r.ExtensionKey.Hive}\{r.ExtensionKey.PhysicalSubKey}->{r.ProgId}",
            var other => ScanWorld.Text(other),
        }).ToUpperInvariant()).Order(StringComparer.Ordinal)];

    private static List<string> Expect(params string[] items) => [.. items.Select(i => i.ToUpperInvariant()).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_OwnProgIdAndScheme_Found_ForeignCommandForeignArgumentsAndNestedRegistration_NotOffered()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe").AddFile(Root + @"\plugins\inner\inner.exe");
        world.Anchors.Add("inner", "Inner Tool", Root + @"\plugins\inner", icon: Root + @"\plugins\inner\inner.exe");
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "Viewer.Document", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\viewer", "URL Protocol", RegistryValue.String(string.Empty));
        ProgId(registry, Cu, CuClasses, "viewer", $"\"{Exe}\" \"%1\"");
        ProgId(registry, Cu, CuClasses, "Viewer.Foreign", "\"C:\\Other\\other.exe\" \"%1\"");
        ProgId(registry, Cu, CuClasses, "Viewer.Args", $"\"C:\\Other\\other.exe\" \"{Exe}\"");
        ProgId(registry, Cu, CuClasses, "Viewer.Nested", $"\"{Root}\\plugins\\inner\\inner.exe\" \"%1\"");
        ProgId(registry, Cu, CuClasses, "Viewer.Spaced", $"{Exe} \"%1\""); // BUG-036-02: unambiguous, so own
        ProgId(registry, Cu, CuClasses, "Other.Document", Open); // a name that is not the program's: no tree

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect($@"K:{Cu}\{CuClasses}\Viewer.Document", $@"K:{Cu}\{CuClasses}\viewer", $@"K:{Cu}\{CuClasses}\Viewer.Spaced"), Rows(result));
        Assert.All(ScanWorld.All(result).Where(f => f.Group == FindingGroup.Associations), f =>
        {
            Assert.Equal(Confidence.High, f.Confidence);
            Assert.Contains(f.Evidence, e => e.Kind == EvidenceKind.AssociationHandler);
        });
    }

    [Fact]
    public async Task AC01_ConflictOfOwnerIsSkipped_ReadFailureOffersNothing_CancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        world.Anchors.Add("bundle", "Bundle", Root, icon: Exe); // another program shares the very root
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "Viewer.Document", Open);
        ProgId(registry, Cu, CuClasses, "Viewer.Locked", Open);
        registry.DenyAccess(Cu, V64, CuClasses + @"\Viewer.Locked\shell\open\command");
        var targets = await world.CaptureAsync("v");

        var result = await world.ScanAsync(targets, Provider(world));

        Assert.Empty(Rows(result));
        var skipped = Assert.Single(ScanWorld.All(result), f => f.Group == FindingGroup.Skipped);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);

        for (var i = 0; i < 300; i++)
        {
            ProgId(registry, Lm, LmClasses, $"Viewer.App{i}", Open);
        }

        var recording = new RecordingRegistry(registry);
        var provider = Provider(world, recording);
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
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"{watch.ElapsedMilliseconds} ms");
        Assert.All(recording.Calls, c => Assert.Contains(c.Operation, new[] { "GetKeyInfo", "GetSubKeyNames", "GetValueNames", "GetValue", "GetValueBytes" }));
    }

    [Fact]
    public async Task AC02_OnlyTheOwnCommandValue_NeverTheVerbTheHandlerOrTheirParents()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "txtfile", Open);                       // a Windows ProgID with a hijacked open
        registry.AddValue(Cu, V64, CuClasses + @"\.txt", string.Empty, RegistryValue.String("txtfile"));
        registry.AddValue(Cu, V64, CuClasses + @"\SystemFileAssociations\image\shell\edit\command", string.Empty, RegistryValue.String(Open));
        registry.AddValue(Cu, V64, CuClasses + @"\SystemFileAssociations\image\shell\print\command", string.Empty, RegistryValue.String("\"C:\\Other\\other.exe\""));
        ProgId(registry, Cu, CuClasses, "foofile", "\"C:\\Other\\other.exe\" \"%1\"");
        registry.AddValue(Cu, V64, CuClasses + @"\.foo", string.Empty, RegistryValue.String("foofile"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect(
            $@"V:{Cu}\{CuClasses}\txtfile\shell\open\command|",
            $@"V:{Cu}\{CuClasses}\SystemFileAssociations\image\shell\edit\command|"), Rows(result));
        Assert.DoesNotContain(ScanWorld.All(result), f => f.Target is RegistryKeyTarget);
    }

    [Fact]
    public async Task AC02_AForeignOrUnknownVerbOfTheProgId_NoTreeNoReset_OnlyTheOwnCommandValue()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "Viewer.Document", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\Viewer.Document\shell\print\command", string.Empty, RegistryValue.String("\"C:\\Other\\other.exe\" \"%1\""))
            .AddValue(Cu, V64, CuClasses + @"\.foo", string.Empty, RegistryValue.String("Viewer.Document"));
        ProgId(registry, Cu, CuClasses, "Viewer.Clean", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\Viewer.Clean\shell\edit\command", string.Empty, RegistryValue.String($"\"{Root}\\edit.exe\" \"%1\""));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect($@"K:{Cu}\{CuClasses}\Viewer.Clean", $@"V:{Cu}\{CuClasses}\Viewer.Document\shell\open\command|"), Rows(result));
    }

    [Fact]
    public async Task S1_1_ForeignContentOfTheProgId_NoTree_WindowsLikeProtocolOnlyItsCommandValue()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        // a Windows-like protocol outside the F-008 list: the command replaced by the program's, but a delegate remains
        ProgId(registry, Lm, LmClasses, "viewer-ms", Open);
        registry.AddValue(Lm, V64, LmClasses + @"\viewer-ms\shell\open\command", "DelegateExecute", RegistryValue.String("{1234}"))
            .AddValue(Lm, V64, LmClasses + @"\.vms", string.Empty, RegistryValue.String("viewer-ms"));
        ProgId(registry, Cu, CuClasses, "Viewer.Shellex", Open);
        registry.AddKey(Cu, V64, CuClasses + @"\Viewer.Shellex\shellex\ContextMenuHandlers\{ABCD}");
        ProgId(registry, Cu, CuClasses, "Viewer.Icon", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\Viewer.Icon\DefaultIcon", string.Empty, RegistryValue.String(@"C:\Windows\System32\shell32.dll,3"));
        ProgId(registry, Cu, CuClasses, "Viewer.Good", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\Viewer.Good\DefaultIcon", string.Empty, RegistryValue.String($"\"{Exe}\",0"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect($@"K:{Cu}\{CuClasses}\Viewer.Good", $@"V:{Lm}\{LmClasses}\viewer-ms\shell\open\command|"), Rows(result));
    }

    [Theory]
    [InlineData("microsoft-edge", "Edge Tool", "Microsoft Edge")] // Windows prefix and another installed program
    [InlineData("ms-msdt", "MSDT Tool", null)]                    // Windows prefix only
    [InlineData("steam", "Steam Cleaner", "Steam")]               // another installed program only
    [InlineData("regedit", "Regedit Pro", null)]                  // explicit Windows name
    public async Task S2_1_ProgIdOfWindowsOrOfAnotherProgram_NeverATree_OnlyTheCommandValue(string progId, string target, string? other)
    {
        using var world = new ScanWorld();
        var exe = @"C:\Program Files\Tool\tool.exe";
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add("t", target, @"C:\Program Files\Tool", icon: exe);
        if (other is not null)
        {
            world.Anchors.Files.AddFile(@"C:\Program Files\Other\other.exe");
            world.Anchors.Add("o", other, @"C:\Program Files\Other", icon: @"C:\Program Files\Other\other.exe");
        }

        var registry = world.Anchors.System.Registry;
        registry.AddValue(Lm, V64, $@"{LmClasses}\{progId}", "URL Protocol", RegistryValue.String(string.Empty))
            .AddValue(Lm, V64, $@"{LmClasses}\{progId}\shell\open\command", string.Empty, RegistryValue.String($"\"{exe}\" \"%1\""))
            .AddValue(Lm, V64, LmClasses + @"\.zz", string.Empty, RegistryValue.String(progId));

        var result = await world.ScanAsync(await world.CaptureAsync("t"), Provider(world));

        Assert.DoesNotContain(ScanWorld.All(result), f => f.Target is RegistryKeyTarget or AssociationResetTarget);
        Assert.Equal(Expect($@"V:{Lm}\{LmClasses}\{progId}\shell\open\command|"), Rows(result));
    }

    [Fact]
    public async Task R1_2_ProgIdMatchingOnlyThePublishersToken_IsNotAUniqueName()
    {
        using var world = new ScanWorld();
        world.Anchors.Files.AddFile(Exe);
        world.Anchors.Add("v", "Viewer", Root, icon: Exe, publisher: "Zorbix Software");
        ProgId(world.Anchors.System.Registry, Cu, CuClasses, "Zorbix.Doc", Open);

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(Rows(result));
    }

    [Fact]
    public async Task AC03_ResetOnlyInClasses_NeverFileExtsOpenWithSystemAssociationsEmptyOrAmbiguous_ExtensionKeyNeverOffered()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "Viewer.Document", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\.foo", string.Empty, RegistryValue.String("Viewer.Document"))
            .AddValue(Cu, V64, CuClasses + @"\.empty", string.Empty, RegistryValue.String(string.Empty))
            .AddValue(Cu, V64, CuClasses + @"\.foreign", string.Empty, RegistryValue.String("Other.Document"))
            .AddValue(Cu, V64, CuClasses + @"\SystemFileAssociations\.sys", string.Empty, RegistryValue.String("Viewer.Document"))
            .AddValue(Cu, V64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.bar\UserChoice", "ProgId", RegistryValue.String("Viewer.Document"))
            .AddValue(Cu, V64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.bar", "x", RegistryValue.String("y"))
            .AddValue(Cu, V64, @"Software\Microsoft\Windows\CurrentVersion\OpenWith\FileExts\.baz", string.Empty, RegistryValue.String("Viewer.Document"));
        // Viewer.Wow in the second container; .amb has a handler in the other scope too.
        ProgId(registry, Cu, CuClasses + @"\WOW6432Node", "Viewer.Wow", Open);
        registry.AddValue(Cu, V64, CuClasses + @"\WOW6432Node\.wow", string.Empty, RegistryValue.String("Viewer.Wow"));
        registry.AddValue(Cu, V64, CuClasses + @"\.amb", string.Empty, RegistryValue.String("Viewer.Document"))
            .AddValue(Lm, V64, LmClasses + @"\.amb", string.Empty, RegistryValue.String("Other.Document"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Equal(Expect(
            $@"K:{Cu}\{CuClasses}\Viewer.Document", $@"K:{Cu}\{CuClasses}\WOW6432Node\Viewer.Wow",
            $@"R:{Cu}\{CuClasses}\.foo->Viewer.Document", $@"R:{Cu}\{CuClasses}\WOW6432Node\.wow->Viewer.Wow"), Rows(result));
        Assert.DoesNotContain(ScanWorld.All(result), f => f.Target is RegistryKeyTarget { Key.Name: ".foo" });
    }

    [Fact]
    public async Task AC03_ProgIdKnownToBothScopes_IsAmbiguous_NothingOffered()
    {
        using var world = NewWorld();
        var registry = world.Anchors.System.Registry;
        ProgId(registry, Cu, CuClasses, "Viewer.Document", Open);
        ProgId(registry, Lm, LmClasses, "Viewer.Document", "\"C:\\Other\\other.exe\" \"%1\"");
        registry.AddValue(Lm, V64, LmClasses + @"\.foo", string.Empty, RegistryValue.String("Viewer.Document"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world));

        Assert.Empty(Rows(result));
    }

    [Theory]
    [InlineData("\"C:\\Zorbix\\z.exe\" \"%1\"", "C:\\Zorbix\\z.exe")]
    [InlineData("\"C:\\Zorbix\\z.exe\" /open \"%L\" %*", "C:\\Zorbix\\z.exe")]
    [InlineData("C:\\Zorbix\\z.exe %1", "C:\\Zorbix\\z.exe")]
    [InlineData("\"%1\\z.exe\"", null)]
    [InlineData("C:\\Program Files\\Zorbix\\z.exe %1", "C:\\Program Files\\Zorbix\\z.exe")] // BUG-036-02: no shorter reading
    [InlineData("\"C:\\Zorbix\\z.exe\" \"C:\\Other\\o.exe\"", "C:\\Zorbix\\z.exe")]
    public void Command_PlaceholdersOnlyInTheArguments(string command, string? expected)
    {
        using var world = new ScanWorld();

        var parsed = StartupLocations.ParseCommand(RegistryValue.String(command), world.Anchors.Normalizer, world.Anchors.Files)?.Exe;

        Assert.Equal(expected?.ToUpperInvariant(), parsed?.Value.ToUpperInvariant());
    }
}
