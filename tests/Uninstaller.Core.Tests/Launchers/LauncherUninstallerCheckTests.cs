using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>F-057 / P-71 safety round 3: the dialog and the guard choose the method like the workflow, over the real catalog and methods
/// (S-17: fakes only). A game or a launcher with a working uninstaller is never removed without it.</summary>
public sealed class LauncherUninstallerCheckTests : IDisposable
{
    private const string Folder = @"D:\Lib\common\Game";
    private const string LauncherExe = @"D:\Launcher\l.exe";
    private static readonly LauncherRemoval Command = new(LauncherRemovalKind.Command, LauncherExe, "--uninstall {id}");

    private readonly TestProvider _provider = new();
    private readonly LauncherWorld _w;
    private readonly FakeProcessRunner _runner = new();
    private readonly LauncherUninstallMethod _launcher;
    private readonly RegistryUninstallMethod _registry;

    public LauncherUninstallerCheckTests()
    {
        _w = new LauncherWorld(_provider);
        _w.Files.AddFile(LauncherExe).AddFile(@"D:\Launcher\uninst.exe").AddFile(Folder + @"\unins000.exe").AddFile(@"D:\Other\x.exe");
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { SilentUninstall = true, QuarantineFolder = @"C:\$UninstallerQuarantine" });
        _registry = new RegistryUninstallMethod(_w.Files, _w.World.System.Environment, _w.World.System.Registry, _runner, new MemoryJournal(),
            new FakeTimeProvider(), new ListLogger<RegistryUninstallMethod>(), settings, new FakeMsiInstaller(), new FakePackageManager(), new FakePackageRemover());
        _launcher = new LauncherUninstallMethod(_w.Hub, _w.Files, new CountingStarter(), new MemoryJournal(), new FakeTimeProvider(),
            new ListLogger<LauncherUninstallMethod>(), _registry);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _w.Dispose();

    private void Scan(LauncherRemoval? removal, string? keyName = null, string? launcherKey = null) =>
        _provider.Scan = new LauncherScan(true, LauncherExe, InstallFolder: @"D:\Launcher", UninstallKeyName: launcherKey, LibraryRoots: [@"D:\Lib"],
            Games: [new LauncherGame("g1", "Game", InstallFolder: Folder, FolderIsOwn: true, UninstallKeyName: keyName, Removal: removal)]);

    private async Task<(InstalledProgram Program, UninstallerCheck Check, ForcedAssessment Forced)> AskAsync(string name)
    {
        var snapshot = await _w.LoadAsync();
        var program = snapshot.Programs.Single(p => p.DisplayName == name);
        var chain = new UninstallerCheckChain([_launcher, _registry]);
        return (program, await chain.CheckAsync(program, Ct), await new ForcedUninstallGuard(chain).AssessAsync(program, snapshot, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameRemovedByTheLauncher_HasAnUninstaller(bool withEntry)
    {
        if (withEntry)
        {
            _w.Registry("GameKey").Program("Game", "\"" + LauncherExe + "\" --uninstall g1");
        }

        Scan(Command, withEntry ? "GameKey" : null);

        var (_, check, forced) = await AskAsync("Game");

        Assert.Equal(new UninstallerCheck(LauncherExe, null), check);
        Assert.Equal(new ForcedAssessment(null, NativeAvailable: true), forced);
    }

    [Theory]
    [InlineData("unins000.exe", true)]
    [InlineData("gone.exe", false)]
    public async Task GameWithItsOwnUninstaller_HasIt_UnlessTheFileIsMissing(string file, bool exists)
    {
        _w.Registry("GameKey").Program("Game", "\"" + Folder + "\\" + file + "\"");
        Scan(new LauncherRemoval(LauncherRemovalKind.NativeUninstaller), "GameKey");

        var (_, check, forced) = await AskAsync("Game");

        Assert.Equal(exists ? new UninstallerCheck(Folder + @"\" + file, null) : new UninstallerCheck(null, NativeReason.MissingFile), check);
        Assert.Equal(new ForcedAssessment(null, NativeAvailable: exists) { UninstallerMissing = !exists }, forced);
    }

    [Fact]
    public async Task TheLauncherItself_IsRemovedByItsOwnUninstaller()
    {
        _w.Registry("LauncherKey").Program("Launcher", @"""D:\Launcher\uninst.exe"" /ask").Text("QuietUninstallString", @"""D:\Launcher\uninst.exe"" /S");
        Scan(Command, launcherKey: "LauncherKey");

        var (program, check, forced) = await AskAsync("Launcher");

        Assert.Equal(LauncherRole.Launcher, program.Data.LauncherRole);
        Assert.Equal(@"D:\Launcher\uninst.exe", check.Executable);
        Assert.True(forced.NativeAvailable);
        Assert.False(await _launcher.IsAvailableAsync(program, Ct));
        Assert.True(await _registry.IsAvailableAsync(program, Ct));

        _runner.FailStart = true; // the world must stay as it is; the command itself is what matters
        var result = await _registry.RunAsync(program, null, Ct);
        Assert.Equal((NativeOutcome.StartFailed, NativeReason.SystemError), (result.Outcome, result.Reason));
        Assert.Same(program, result.Program);
        var recheck = await _registry.RecheckAsync(result with { Outcome = NativeOutcome.WaitStopped }, Ct);
        Assert.Equal((NativeOutcome.WaitStopped, false), (recheck.Outcome, recheck.EntryGone));
        Assert.Same(program, recheck.Program);
        Assert.Equal((@"D:\Launcher\uninst.exe", "/ask"), Assert.Single(_runner.Calls));
    }

    [Fact]
    public async Task LauncherOrMethodNotFound_ProvesNothing()
    {
        Scan(Command with { Executable = @"D:\Launcher\gone.exe" });
        var (_, check, forced) = await AskAsync("Game");
        Assert.Equal(NativeReason.LauncherNotFound, check.Reason);
        Assert.Equal(ForcedRefusal.Unclear, forced.Refusal);

        Scan(null);
        Assert.Equal(ForcedRefusal.Unclear, (await AskAsync("Game")).Forced.Refusal);
        Scan(new LauncherRemoval(LauncherRemovalKind.NativeUninstaller)); // its entry is not linked
        Assert.Equal(ForcedRefusal.Unclear, (await AskAsync("Game")).Forced.Refusal);

        Scan(Command with { Executable = @"D:\Other\x.exe" });
        Assert.Equal(ForcedRefusal.Unclear, (await AskAsync("Game")).Forced.Refusal);
    }
}
