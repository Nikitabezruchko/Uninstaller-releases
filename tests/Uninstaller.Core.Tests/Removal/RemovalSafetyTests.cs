using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

public sealed class RemovalSafetyTests
{
    private readonly RemovalFixture _f = new();

    [Theory]
    [InlineData(RegistryView.Registry64, true)]
    [InlineData(RegistryView.Registry32, false)]
    public async Task SharedCounter_CannotStripProtectionFromLaterFileOrTree(RegistryView view, bool tree)
    {
        const string dll = App + @"\x.dll";
        const string counters = SharedFileData.SharedDllsKey;
        const RegistryHive hive = RegistryHive.LocalMachine;
        _f.Fs.AddFile(dll);
        _f.Registry.AddValue(hive, view, counters, dll, RegistryValue.DWord(1));
        var counter = _f.Find(new RegistryValueTarget(_f.World.Key(@"HKLM\" + counters, view), dll));
        var file = tree ? Whole(_f.File(App, true)) : _f.File(dll);
        _f.Registry.AddValue(hive, view, counters, dll, RegistryValue.DWord(2));
        var result = await _f.Execute(file, counter);
        Assert.All(result.Items, i => Assert.Equal("S-09", i.ReasonCode));
        Assert.Equal(RegistryValue.DWord(2), _f.Registry.GetValue(hive, view, counters, dll));
        Assert.True(_f.Fs.Exists(dll));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task ChangedStartupValue_UnregisteredReplacementAndUnprovenSharedValueStay()
    {
        _f.Registry.AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        var startup = _f.Reg(Run, "App");
        var other = RegistryValue.String(@"D:\Portable\other.exe");
        _f.Registry.AddValue(Cu, View, Run, "App", other).AddValue(Cu, View, Run, "Unknown", other);
        var result = await _f.Execute(startup, _f.Find(new RegistryValueTarget(_f.World.Key(@"HKCU\" + Run), "Unknown")));
        Assert.All(result.Items, i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.Equal(other, _f.Registry.GetValue(Cu, View, Run, "App"));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscordAndSteam_AllSelectableFindings_RequireCurrentHighEvidenceForWholeKey(bool changed)
    {
        using var catalog = new AnchorWorld();
        const string root = @"C:\Program Files\Discord";
        const string game = @"D:\Steam\games\Bar";
        const string steamKey = @"Software\Valve\Steam";
        const string plugin = game + @"\discord-rpc.dll";
        catalog.Add("d", "Discord", root);
        catalog.Add("steam", "Steam", @"D:\Steam");
        catalog.Add("bar", "Bar", game);
        _f.Targets = await catalog.CaptureAsync("d");
        var index = await catalog.IndexAsync(_f.Targets);
        _f.Fs.AddFile(root + @"\Discord.exe", "data").AddFile(plugin, "plugin");
        _f.Registry.AddValue(Cu, View, Key, "InstallDir", RegistryValue.String(root))
            .AddValue(Cu, View, steamKey, "Plugin", RegistryValue.String(plugin));
        var env = _f.World.System.Environment;
        var normalizer = _f.Normalizer;
        var paths = new RegistryValuePathReader(normalizer);
        var walker = new FolderConsolidator(_f.Fs, _f.Registry, env, normalizer, paths, new ListLogger<FolderConsolidator>());
        var scanner = new LeftoverScanner(
            [new FileLeftoverProvider(env, _f.Fs, _f.Registry, normalizer, new ListLogger<FileLeftoverProvider>()),
             new RegistryLeftoverProvider(_f.Registry, _f.Fs, env, normalizer, paths, new ListLogger<RegistryLeftoverProvider>())],
            _f.Guard, _f.World.Settings, walker, new ScanOptions(2), _f.World.Clock, new ListLogger<LeftoverScanner>());
        var scan = await scanner.ScanAsync(new(_f.Targets, index, catalog.Snapshot()), null, Ct);
        var selected = ScanWorld.All(scan).Where(f => f.IsSelectable).ToArray();
        var key = Assert.Single(selected, f => f.Target is RegistryKeyTarget);
        Assert.Equal(ContentMode.Whole, key.Contents!.Mode);
        Assert.Contains(key.Evidence, e => e.Kind == EvidenceKind.ValueReferencesInstallRoot);
        if (changed)
        {
            _f.Registry.AddValue(Cu, View, Key, "InstallDir", RegistryValue.String(@"D:\Portable"))
                .AddKey(Cu, View, Key + @"\New");
        }

        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [.. selected]), index, cancellationToken: Ct);
        var item = Assert.Single(result.Items, i => i.Finding == key);
        Assert.Equal(changed ? RemovalStatus.Skipped : RemovalStatus.Quarantined, item.Status);
        Assert.Equal(changed, _f.Registry.KeyExists(Cu, View, Key + @"\New"));
        Assert.False(_f.Fs.Exists(root));
        Assert.True(_f.Fs.Exists(plugin));
        Assert.Equal(RegistryValue.String(plugin), _f.Registry.GetValue(Cu, View, steamKey, "Plugin"));
        Assert.Empty(_f.World.MutationsUnder(@"D:\Steam"));
        Assert.Empty(_f.World.MutationsUnder(@"HKCU\" + steamKey));
        if (changed)
        {
            Assert.Empty(_f.World.MutationsUnder(@"HKCU\" + Key));
        }
    }

    [Fact]
    public async Task ReadOnlyHardLink_OnlySelectedNameMoves()
    {
        const string source = App + @"\mine.dll";
        const string other = @"C:\Windows\other.dll";
        _f.Fs.AddFile(source, "abc").AddFile(other, "abc").ShareIdentity(source, other);
        _f.Fs.SetAttributes(source, FileAttributes.ReadOnly);
        _f.Fs.SetAttributes(other, FileAttributes.ReadOnly);
        var before = _f.Fs.GetObjectIdentity(other);
        var item = Assert.Single((await _f.Execute(_f.File(source))).Items);
        Assert.Equal(RemovalStatus.Quarantined, item.Status);
        Assert.False(_f.Fs.Exists(source));
        Assert.Equal(before, _f.Fs.GetObjectIdentity(other));
        Assert.True(_f.Fs.GetEntry(other)!.Attributes.HasFlag(FileAttributes.ReadOnly));
        var slot = Assert.Single(_f.World.Mutations.Removals).Detail!;
        Assert.Equal(before, _f.Fs.GetObjectIdentity(slot));
        Assert.True(_f.Fs.GetEntry(slot)!.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(2, _f.World.Mutations.All.Count(m => m.Kind == MutationKind.SetAttributes && (m.Target == source || m.Target == other)));
    }

    [Fact]
    public async Task ForeignInstallations_ProtectDiscordSubfolderAndSteamLibrary()
    {
        using var catalog = new AnchorWorld();
        catalog.Add("d", "Discord", App);
        _f.Targets = await catalog.CaptureAsync("d");
        const string game = @"D:\Games\Bar";
        const string dll = game + @"\discord-rpc.dll";
        catalog.Add("foo", "Other", App + @"\Foo");
        catalog.Add("steam", "Steam", @"D:\Games");
        catalog.Add("bar", "Bar", game);
        var index = await catalog.IndexAsync(_f.Targets);
        _f.Fs.AddFile(dll).AddFile(App + @"\Foo\keep").AddFile(App + @"\own", "abc");
        var plan = new RemovalPlan(_f.Targets, [Whole(_f.File(App, true)), _f.File(dll), _f.File(App + @"\own")]);
        var result = await _f.Executor().ExecuteAsync(plan, index, cancellationToken: Ct);
        Assert.Equal(["S-05", "S-05", null], result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.Fs.Exists(dll));
        Assert.Empty(_f.World.MutationsUnder(game));
        var move = Assert.Single(_f.World.Mutations.Removals);
        Assert.True(_f.Fs.Exists(move.Detail!));
    }

    [Fact]
    public async Task ProtectedPaths_CommonKeys_Alias_NoChanges()
    {
        _f.Fs.AddShortName(@"C:\Windows", "WIN");
        var bad = _f.Find(new FileSystemTarget(new NormalizedPath("", ["%APPDATA%", "X"]), false));
        var result = await _f.Execute(_f.File(@"C:\Program Files", true), _f.File(@"C:\$UninstallerQuarantine", true),
            _f.Find(new RegistryKeyTarget(_f.World.Key(@"HKLM\Software"))), bad, _f.File(@"C:\WIN", true),
            _f.Reg(Run), _f.Reg(@"Software\Classes\http"), _f.Reg(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            _f.File(@"C:\Program Files (Arm)", true), _f.File(@"C:\Program Files\Windows Defender\x"));
        Assert.Equal(["S-03", "S-03", "S-04", "S-19", "S-19", "S-04", "S-04", "S-04", "S-03", "S-03"],
            result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task JunctionAncestorRejected_OnlyLinkItselfMoves()
    {
        const string link = App + @"\cache";
        _f.Fs.AddFile(@"C:\Windows\keep", "x").AddJunction(link, @"C:\Windows");
        var result = await _f.Execute(_f.File(link + @"\keep"), _f.File(link, true));
        Assert.Equal("S-13", result.Items[0].ReasonCode);
        Assert.Equal(RemovalStatus.Quarantined, result.Items[1].Status);
        Assert.True(_f.Fs.GetEntry(Assert.Single(_f.World.Mutations.Removals).Detail!)!.IsReparsePoint);
        Assert.Empty(_f.World.MutationsUnder(@"C:\Windows"));
    }

    [Fact]
    public async Task SharedDllAndRemovableVolume_NoOperations()
    {
        const string dll = @"C:\Program Files\Common Files\x.dll";
        _f.World.System.Environment.AddVolume(@"E:\", VolumeKind.Removable);
        _f.Fs.AddFile(dll).AddFile(@"E:\app\x");
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs", dll, RegistryValue.DWord(2));
        var result = await _f.Execute(_f.File(dll), _f.File(@"E:\app\x"));
        Assert.Equal(["S-09", "UnsupportedVolume"], result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileIdentityChanged_AtGuardOrRename_ReplacementStays(bool duringCheck)
    {
        const string source = App + @"\a";
        const string other = App + @"\b";
        _f.Fs.AddFile(source).AddFile(other);
        var guard = Substitute.For<ISafetyGuard>();
        guard.Recheck(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(c =>
        {
            if (duringCheck)
            {
                _f.Fs.ShareIdentity(source, other);
            }

            return SafetyVerdict.Allow(c.Arg<FindingTarget>());
        });
        _f.Fs.OnOperation = (op, path) =>
        {
            if (!duringCheck && op == FakeFileSystemOperation.Move && path == source)
            {
                _f.Fs.ShareIdentity(source, other);
            }
        };
        var result = await _f.Executor(guard).ExecuteAsync(new(_f.Targets, [_f.File(source)]), _f.Index, cancellationToken: Ct);
        Assert.Equal("ObjectChanged", Assert.Single(result.Items).ReasonCode);
        Assert.True(_f.Fs.Exists(source));
        Assert.Empty(_f.World.MutationsUnder(source));
        if (duringCheck)
        {
            Assert.True(_f.World.Mutations.IsEmpty);
        }
    }

    [Fact]
    public async Task UnreadableIdentity_AndReadOnlyHardLink_NoAttributeChanges()
    {
        const string source = App + @"\a.dll";
        const string other = @"C:\Windows\other.dll";
        _f.Fs.AddFile(source).AddFile(other).ShareIdentity(source, other);
        _f.Fs.SetAttributes(source, FileAttributes.ReadOnly);
        _f.Fs.InjectFault(FakeFileSystemOperation.GetQuarantineSourceIdentity, source, IoErrorKind.AccessDenied);
        Assert.Equal("CheckFailed", Assert.Single((await _f.Execute(_f.File(source))).Items).ReasonCode);
        Assert.Contains(_f.Log.Warnings, entry => entry.Exception is SystemIoException); // the reason is not lost
        _f.Fs.InjectFault(FakeFileSystemOperation.Move, source, IoErrorKind.AccessDenied);
        Assert.Equal("MultipleHardLinks", Assert.Single((await _f.Execute(_f.File(source))).Items).ReasonCode);
        Assert.Single(_f.World.Mutations.All, m => m.Kind == MutationKind.SetAttributes && m.Target == source);
        Assert.Empty(_f.World.MutationsUnder(other));
    }

    [Fact]
    public async Task AbsentBusyAndUnavailableVolume_DoNotBlockOtherVolume()
    {
        const string source = App + @"\busy";
        _f.Fs.AddFile(source).MarkBusy(source).AddFile(@"D:\app\x").AddFile(@"C:\$UninstallerQuarantine");
        var first = await _f.Execute(_f.File(App + @"\missing"), _f.File(source), _f.File(@"D:\app\x"));
        Assert.Equal([RemovalStatus.AlreadyAbsent, RemovalStatus.Failed, RemovalStatus.Quarantined], first.Items.Select(i => i.Status));
        _f.Fs.AddFile(@"D:\app\busy").MarkBusy(@"D:\app\busy");
        Assert.Equal("Busy", Assert.Single((await _f.Execute(_f.File(@"D:\app\busy"))).Items).ReasonCode);
    }
}
