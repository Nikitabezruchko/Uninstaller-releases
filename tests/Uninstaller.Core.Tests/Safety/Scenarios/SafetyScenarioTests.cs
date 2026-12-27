using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Removal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>Attack scenarios of F-008 «Безопасность» (design §9: S03_UninstallerToken, S13_JunctionToWindows, S19_EmptyInstallLocation).</summary>
public sealed class SafetyScenarioTests
{
    [Theory]
    [InlineData(@"C:\Windows\System32\evil.dll", SafetyRuleId.S03)]
    [InlineData(@"C:\Windows.\evil.dll", SafetyRuleId.S03)]
    [InlineData(RestoreFixture.Config, SafetyRuleId.S13)]
    [InlineData(@"C:\$UninstallerQuarantine\victim", SafetyRuleId.S03)]
    public async Task Restore_DestinationTampering_RefusedAndAudited(string path, SafetyRuleId rule)
    {
        var f = new RestoreFixture();
        var handle = f.File(path);
        if (rule == SafetyRuleId.S13)
        {
            f.Fs.AddJunction(RestoreFixture.App, @"C:\Windows");
        }

        var outcome = Assert.Single((await f.Restore()).Items).Outcome;
        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.Equal(rule, outcome.Rule);
        Assert.True(f.Fs.Exists(handle.SlotPath!));
        Assert.Empty(f.World.Mutations.Removals);
        Assert.Contains(f.World.Journal.Entries, e => e.Data.GetValueOrDefault("rule") == rule.ToCode());
    }

    [Fact]
    public async Task S08_Run_OnlyTheNamedValueIsExportedAndRemoved()
    {
        var world = new QuarantineWorld();
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        var key = world.Key(@"HKCU\" + run);
        var registry = world.System.Registry;
        registry.AddValue(key.Hive, RegistryView.Registry64, run, "App", RegistryValue.String("app.exe"))
            .AddValue(key.Hive, RegistryView.Registry64, run, "Other", RegistryValue.String("other.exe"));
        var session = world.CreateStore().OpenSession(QuarantineWorld.Info());
        var result = await session.QuarantineValueAsync(key, "App", TestContext.Current.CancellationToken);

        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.Equal(["Other"], registry.GetValueNames(key.Hive, RegistryView.Registry64, run));
        Assert.Equal(RegistryValue.String("other.exe"), registry.GetValue(key.Hive, RegistryView.Registry64, run, "Other"));
        var snapshot = RegFileReader.TryRead(world.Fs.ReadAllBytes(result.Item!.SlotPath!), out _)!;
        Assert.Equal(run, snapshot.RootPhysicalSubKey);
        Assert.Equal("App", Assert.Single(Assert.Single(snapshot.Keys).Values).Name);
    }

    [Fact]
    public async Task S19_SameKeyInBothViews_OnlyPhysical32BitKeyIsRemoved()
    {
        var world = new QuarantineWorld();
        const string path = @"SOFTWARE\Foo";
        var key = world.Key(@"HKLM\" + path, RegistryView.Registry32);
        var registry = world.System.Registry;
        registry.AddKey(key.Hive, RegistryView.Registry64, path).AddKey(key.Hive, RegistryView.Registry32, path);
        var session = world.CreateStore().OpenSession(QuarantineWorld.Info());
        var result = await session.QuarantineKeyAsync(key, TestContext.Current.CancellationToken);

        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Foo", Assert.Single(world.Mutations.Removals).Target, ignoreCase: true);
        Assert.All(registry.QueryLog, q => Assert.True(q.Hive == RegistryHive.LocalMachine && q.View == RegistryView.Registry64));
        Assert.True(registry.KeyExists(key.Hive, RegistryView.Registry64, path));
        Assert.False(registry.KeyExists(key.Hive, RegistryView.Registry32, path));
        Assert.Contains("\"view\":\"32\"", world.Lines(result.Item!.ManifestPath)[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task S13_ChildLink_SkipsEntireTreeBeforePlanning()
    {
        var world = new QuarantineWorld();
        var key = world.Key(@"HKCU\Software\Acme\App");
        var registry = world.System.Registry;
        registry.AddLink(key.Hive, RegistryView.Registry64, key.PhysicalSubKey + @"\Link", @"\REGISTRY\MACHINE\SOFTWARE\Microsoft");
        var session = world.CreateStore().OpenSession(QuarantineWorld.Info());
        var result = await session.QuarantineKeyAsync(key, TestContext.Current.CancellationToken);

        Assert.Equal(RegistryQuarantineStatus.SkippedRegistryLink, result.Status);
        Assert.Equal(@"HKCU\Software\Acme\App\Link", result.ProblemKey);
        Assert.True(world.Mutations.IsEmpty);
        Assert.All(registry.QueryLog, q => Assert.True(q.Hive == RegistryHive.CurrentUser && q.View == RegistryView.Registry64));
    }

    /// <summary>S-03: a program named "Uninstaller" — a naive token search proposes our own data and quarantine; nothing passes.</summary>
    [Theory]
    [InlineData(@"%ProgramData%\Uninstaller", true)]
    [InlineData(@"%ProgramData%\Uninstaller\settings.json", false)]
    [InlineData(@"%ProgramData%\Uninstaller\journal", true)]
    [InlineData(@"C:\$UninstallerQuarantine", true)]
    [InlineData(@"C:\$UninstallerQuarantine\0193\manifest.json", false)]
    [InlineData(@"%ProgramFiles%\Uninstaller", true)]
    [InlineData(@"%ProgramFiles%\Uninstaller\Uninstaller.App.exe", false)]
    public void S03_UninstallerToken_OwnFoldersNeverPass(string raw, bool isDirectory)
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\ProgramData\Uninstaller\journal");
        world.Files.AddFile(@"C:\ProgramData\Uninstaller\settings.json");
        world.Files.AddFile(@"C:\$UninstallerQuarantine\0193\manifest.json");
        world.Files.AddFile(@"C:\$UninstallerQuarantine\.uninstaller-quarantine");
        var request = new TargetRequest.File(raw, PathInputKind.Text, isDirectory);

        var evaluated = world.Evaluate(request);
        var target = world.File(Environment(world, raw), isDirectory);

        VerdictAssert.Rejected(evaluated, SafetyRuleId.S03);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S03);
    }

    /// <summary>S-13: a junction in AppData pointing to C:\Windows — only the junction itself may go.</summary>
    [Fact]
    public void S13_JunctionToWindows_OnlyLinkItselfAllowed()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Windows\System32");
        world.Files.AddFile(@"C:\Windows\System32\kernel32.dll");
        world.Files.AddJunction(@"C:\Users\u\AppData\Roaming\Vendor\win", @"C:\Windows");

        foreach (var inside in new[] { @"\System32", @"\System32\kernel32.dll", @"\x" })
        {
            var target = world.File(@"C:\Users\u\AppData\Roaming\Vendor\win" + inside);
            VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
            VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
        }

        VerdictAssert.Allowed(world.Recheck(world.File(@"C:\Users\u\AppData\Roaming\Vendor\win", isDirectory: true)), TargetLinkKind.ReparsePoint);
    }

    /// <summary>S-19: a broken InstallLocation never becomes "delete the root / the current folder".</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    [InlineData(@"%INSTALLDIR%")]
    [InlineData(@"%INSTALLDIR%\")]
    [InlineData(@"\")]
    [InlineData(".")]
    [InlineData(@"C:")]
    [InlineData(@"C:\")]
    public void S19_EmptyInstallLocation_IsNeverATarget(string installLocation)
    {
        using var world = new GuardWorld();

        var verdict = world.Evaluate(new TargetRequest.File(installLocation, PathInputKind.Text, IsDirectory: true));

        Assert.False(verdict.IsAllowed);
        Assert.True(verdict.Rule is SafetyRuleId.S19 or SafetyRuleId.S03, $"{verdict.Rule} {verdict.Reason}");
    }

    /// <summary>S-19: device and volume-GUID forms of C:\Windows are never targets.</summary>
    [Theory]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\Windows")]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789abc}\Windows")]
    [InlineData(@"\\.\C:\Windows")]
    public void S19_DeviceAndVolumeForms_AreUnsupported(string raw)
    {
        using var world = new GuardWorld();

        var verdict = world.Evaluate(new TargetRequest.File(raw, PathInputKind.Literal, IsDirectory: true));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S19, SafetyReason.NotNormalizable);
        Assert.Equal(PathRejectReason.UnsupportedForm, verdict.PathReason);
    }

    /// <summary>
    /// UNC loopback may alias a protected local folder.
    /// </summary>
    [Fact]
    public void LoopbackUnc_OnEveryVolumeRowsReject_ConcretePathsAlsoRejected()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(@"\\localhost\C$\Windows\System32\x")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"\\localhost\C$\ProgramData\Uninstaller\x")), SafetyRuleId.S12, SafetyReason.UnsupportedVolume);
    }

    [Theory]
    [InlineData(false, @"C:\Windows")]
    [InlineData(true, @"C:\Program Files\Other")]
    public async Task Quarantine_MovesJunctionWithoutAccessingTarget(bool busyParent, string target)
    {
        var world = new Quarantine.QuarantineWorld();
        const string app = @"C:\Users\u\AppData\Local\App";
        const string link = app + @"\link";
        world.Fs.AddJunction(link, target).AddFile(target + @"\keep");
        if (busyParent)
        {
            world.Fs.AddFile(app + @"\a.dll", "aa").AddFile(app + @"\sub\b.dat", "bbb")
                .AddFile(app + @"\log.txt", "x").MarkBusy(app + @"\log.txt");
        }

        var recording = new Uninstaller.Testing.Fakes.RecordingFileSystem(world.Fs);
        var store = world.CreateStore(recording);
        var session = store.OpenSession(Quarantine.QuarantineWorld.Info());
        var result = await session.MoveAsync(busyParent ? app : link, QuarantineItemKind.Directory, 6, TestContext.Current.CancellationToken);

        Assert.False(recording.Touched(target));
        Assert.False(world.Fs.Exists(link));
        Assert.Empty(world.Mutations.HardDeletions);
        Assert.Equal(busyParent ? FileMoveStatus.Partial : FileMoveStatus.Moved, result.Status);
        Assert.Equal(busyParent ? 5 : 0, result.MovedBytes);
        Assert.Equal(busyParent ? 3 : 1, result.Moved.Count);
        var items = (await store.EnumerateAsync(TestContext.Current.CancellationToken)).Single().Parts.Single().Items;
        var movedLink = Assert.Single(items, i => i.Kind == QuarantineItemKind.Link);
        Assert.Equal(link, movedLink.Source);
        var slot = result.Moved.Single(m => m.Number == movedLink.Number).SlotPath!;
        Assert.Equal(target, world.Fs.GetEntry(slot)!.ReparsePoint!.Target);
        if (busyParent)
        {
            Assert.Contains(new FileMoveIssue(app + @"\log.txt", IoErrorKind.Busy), result.Remaining);
            Assert.Contains(items, i => i.Source == app + @"\sub" && i.SizeBytes == 3 && i.State == QuarantineItemState.InQuarantine);
        }
    }

    private static string Environment(GuardWorld world, string raw) => world.Environment.ExpandEnvironmentVariables(raw);
}
