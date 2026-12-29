using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-057 FR-5, FR-6 (AC-5, AC-11): the closed lists. Pure.</summary>
public sealed class UninstallRefusalTests
{
    private const string Chromium = @"C:\Program Files (x86)\Microsoft\Edge\Application\130.0.1\Installer\setup.exe";
    private const string Plain = @"C:\Program Files\Zephyr\unins000.exe";

    private static InstalledProgram Program(InstallerType type = InstallerType.Unknown, ProgramTraits traits = ProgramTraits.None,
        string source = "registry", ProgramData? data = null) =>
        new(new ProgramId("zephyr"), "Zephyr", source,
            data ?? new ProgramData { DisplayName = "Zephyr", KeyName = "Zephyr", InstallerType = type },
            [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Zephyr"], traits, InstallPathState.Present);

    private static NativeResult Error(int code, string executable = Plain, InstallerType type = InstallerType.Unknown, bool gone = false) =>
        new(Guid.NewGuid(), Program(type), NativeOutcome.Error, TimeSpan.Zero, gone, code) { Executable = executable };

    private static NativeResult NotStarted(int error, NativeReason reason = NativeReason.SystemError) =>
        new(Guid.NewGuid(), Program(), NativeOutcome.StartFailed, TimeSpan.Zero, false, Reason: reason, SystemError: error) { Executable = Plain };

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(193)]
    [InlineData(216)]
    [InlineData(225)]
    [InlineData(1260)]
    [InlineData(4551)]
    [InlineData(14001)]
    public void AC5_AFileThatDidNotOpen_IsARefusal(int error) => Assert.True(UninstallRefusal.IsRefusal(NotStarted(error)));

    [Theory]
    [InlineData(1605)]
    [InlineData(1612)]
    [InlineData(1619)]
    [InlineData(1620)]
    public void AC5_AnMsiCode_IsARefusalOnlyForMsi(int code)
    {
        Assert.True(UninstallRefusal.IsRefusal(Error(code, type: InstallerType.Msi)));
        Assert.False(UninstallRefusal.IsRefusal(Error(code)));
    }

    [Fact]
    public void AC5_Code93OfChromium_AndACrash_AreRefusals()
    {
        Assert.True(UninstallRefusal.IsRefusal(Error(93, Chromium)));
    }

    [Theory]
    [InlineData(unchecked((int)0xC0000005))]
    [InlineData(unchecked((int)0xC0000409))]
    [InlineData(unchecked((int)0xC0000374))]
    [InlineData(unchecked((int)0xC00000FD))]
    [InlineData(unchecked((int)0xC0000135))]
    [InlineData(unchecked((int)0xC0000139))]
    [InlineData(unchecked((int)0xC000007B))]
    public void AC5_ACrash_IsARefusal_UnlessItsProcessesOutlivedIt(int code)
    {
        Assert.True(UninstallRefusal.IsRefusal(Error(code)));
        Assert.False(UninstallRefusal.IsRefusal(Error(code) with { ChildrenOutlivedRoot = true }));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(21)]
    [InlineData(29)]
    [InlineData(60)]
    [InlineData(1223)]
    [InlineData(1602)]
    [InlineData(1604)]
    [InlineData(1618)]
    [InlineData(3010)]
    [InlineData(1641)]
    [InlineData(unchecked((int)0x800704C7))]
    [InlineData(unchecked((int)0x80070642))]
    [InlineData(unchecked((int)0xC000013A))]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(unchecked((int)0xD0000000))]
    [InlineData(1603)]
    [InlineData(unchecked((int)0xCFFFFFFF))] // a hung window closed by the user
    [InlineData(unchecked((int)0xC000026B))] // a logoff
    [InlineData(unchecked((int)0xC0000142))]
    public void AC5_AnExcludedOrUnknownCode_IsNeverARefusal(int code) =>
        Assert.False(UninstallRefusal.IsRefusal(Error(code, Chromium, InstallerType.Msi)));

    [Fact]
    public void AC5_EverythingElse_IsNotARefusal()
    {
        Assert.False(UninstallRefusal.IsRefusal(Error(93))); // not the Chromium setup
        Assert.False(UninstallRefusal.IsRefusal(Error(93, @"C:\App\latest\Installer\setup.exe")));
        Assert.False(UninstallRefusal.IsRefusal(Error(93, Chromium, gone: true)));
        Assert.False(UninstallRefusal.IsRefusal(NotStarted(1223))); // "no" to UAC
        Assert.False(UninstallRefusal.IsRefusal(NotStarted(5, NativeReason.VerificationFailed)));
        Assert.False(UninstallRefusal.IsRefusal(NotStarted(5, NativeReason.UnelevatedRequired)));
        Assert.False(UninstallRefusal.IsRefusal(NotStarted(5) with { Executable = null })); // nothing of the program was run
        foreach (var outcome in Enum.GetValues<NativeOutcome>().Where(o => o is not (NativeOutcome.Error or NativeOutcome.StartFailed)))
        {
            Assert.False(UninstallRefusal.IsRefusal(Error(93, Chromium) with { Outcome = outcome }));
        }

        Assert.False(UninstallRefusal.IsRefusal(Error(93, Chromium) with { Reason = NativeReason.WaitFailed }));
    }

    [Fact]
    public void AC11_WhomTheRefusalRuleCovers()
    {
        Assert.True(UninstallRefusal.Covers(Program()));
        Assert.True(UninstallRefusal.Covers(Program(InstallerType.Msi, ProgramTraits.Game)));
        // A GOG game listed by its launcher, with an Uninstall entry and an exe of its own.
        var gog = new ProgramData { DisplayName = "Zephyr", KeyName = "1_is1", LauncherId = "gog", UninstallString = new(Plain, false) };
        var own = Program(source: "launchers", data: gog) with { Registrations = [new ProgramData { KeyName = "1_is1" }] };
        Assert.True(UninstallRefusal.Covers(own));

        Assert.False(UninstallRefusal.Covers(Program(traits: ProgramTraits.System | ProgramTraits.NoLeftoverSearch)));
        Assert.False(UninstallRefusal.Covers(Program(traits: ProgramTraits.Launcher)));
        Assert.False(UninstallRefusal.Covers(Program(traits: ProgramTraits.AntiCheat)));
        Assert.False(UninstallRefusal.Covers(Program(data: new() { SystemComponent = true })));
        Assert.False(UninstallRefusal.Covers(Program(InstallerType.Store, source: "store")));
        Assert.False(UninstallRefusal.Covers(Program(InstallerType.Scoop)));
        Assert.False(UninstallRefusal.Covers(Program(InstallerType.Chocolatey)));
        Assert.False(UninstallRefusal.Covers(Program(data: new() { LauncherRole = LauncherRole.Launcher })));
        Assert.False(UninstallRefusal.Covers(Program(data: new() { UninstallString = new(@"""C:\Steam\steam.exe"" steam://uninstall/1", false) })));
        Assert.False(UninstallRefusal.Covers(Program(source: "launchers", data: gog with { LauncherRole = LauncherRole.Game }))); // no entry of its own
        Assert.False(UninstallRefusal.Covers(Program() with { LinkedKeys = [] }));
    }
}
