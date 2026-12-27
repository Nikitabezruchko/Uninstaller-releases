using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-017 AC-5…AC-9, AC-18. Fakes only (S-17).</summary>
public sealed class BuiltInProgramClassifierTests
{
    private static readonly DateOnly Today = new(2026, 12, 7);

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly BuiltInProgramClassifier _classifier = new();
    private readonly ClassificationContext _context;

    public BuiltInProgramClassifierTests()
    {
        var checker = new InstallPathChecker(
            new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
        _context = new ClassificationContext(Today, checker.CreateSession());
    }

    private ProgramClassification Classify(ProgramData data) =>
        _classifier.Classify(new InstalledProgram(new ProgramId("p"), data.DisplayName ?? "p", "registry", data, [], ProgramTraits.None, InstallPathState.NoPaths), _context);

    private ProgramTraits Traits(ProgramData data) => Classify(data).Traits;

    [Fact]
    public void Is32Bit_OnlyForX86() // AC-5
    {
        Assert.True(Traits(new() { DisplayName = "A", Architecture = ProgramArchitecture.X86 }).HasFlag(ProgramTraits.Is32Bit));
        Assert.False(Traits(new() { DisplayName = "A", Architecture = ProgramArchitecture.Unknown }).HasFlag(ProgramTraits.Is32Bit));
        Assert.False(Traits(new() { DisplayName = "A", Architecture = ProgramArchitecture.X64 }).HasFlag(ProgramTraits.Is32Bit));
    }

    [Fact]
    public void Hidden_ForSystemComponentNoNameOrParent_NotForOrdinary() // AC-6
    {
        Assert.True(Traits(new() { DisplayName = "A", SystemComponent = true }).HasFlag(ProgramTraits.Hidden));
        Assert.True(Traits(new() { KeyName = "Foo_is1", UninstallString = new RegText("u", false) }).HasFlag(ProgramTraits.Hidden));
        Assert.True(Traits(new() { DisplayName = "A", ParentKeyName = "Office16" }).HasFlag(ProgramTraits.Hidden));
        Assert.False(Traits(new() { DisplayName = "A" }).HasFlag(ProgramTraits.Hidden));
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33130")] // AC-7
    [InlineData("Microsoft .NET Runtime - 8.0.1 (x64)")]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.1 (x64)")]
    [InlineData("Microsoft Edge WebView2 Runtime")]
    [InlineData("Microsoft GameInput")]
    [InlineData("Windows Driver Package - NVIDIA (nvlddmkm) Display")]
    [InlineData("Microsoft DirectX Runtime")]
    [InlineData("Update for Windows (KB5034441)")]
    [InlineData("Microsoft .NET SDK 8.0.404 (x64)")] // S1-2
    [InlineData("Microsoft .NET Core SDK 3.1.426 (x64)")]
    [InlineData("Microsoft Windows Desktop Targeting Pack - 8.0.0 (x64)")]
    [InlineData("Microsoft ASP.NET Core 8.0.0 Targeting Pack (x64)")]
    [InlineData("Microsoft Visual Studio 2010 Tools for Office Runtime (x64)")] // P-07 safety O-6
    [InlineData("Microsoft Visual Studio Tools for Applications 2019")]
    [InlineData("Microsoft Update Health Tools")]
    [InlineData("Windows Software Development Kit - Windows 10.0.22621.2428")]
    [InlineData("Microsoft Windows App Runtime 1.5")]
    public void SystemNames_AreSystemAndNoLeftoverSearch(string name)
    {
        var traits = Traits(new() { DisplayName = name });

        Assert.True(traits.HasFlag(ProgramTraits.System), name);
        Assert.True(traits.HasFlag(ProgramTraits.NoLeftoverSearch), name);
    }

    [Fact]
    public void ReleaseTypeAndKbKeyName_AreSystem() // AC-7
    {
        Assert.True(Traits(new() { DisplayName = "Fix", ReleaseType = "Security Update" }).HasFlag(ProgramTraits.System));
        Assert.True(Traits(new() { KeyName = "KB5034441", UninstallString = new RegText("u", false) }).HasFlag(ProgramTraits.System));
    }

    [Theory]
    [InlineData("Microsoft Visual Studio Code")] // AC-8
    [InlineData("Discord")]
    [InlineData("Steam")]
    [InlineData("Microsoft Edge")]
    [InlineData("Update Manager Pro")]
    [InlineData("Tool KB12345 helper")] // 5 digits
    [InlineData("Tool KB12345678")] // 8 digits
    [InlineData("MyKB1234567")] // not on a word boundary
    public void OrdinaryNames_AreNotSystem(string name) =>
        Assert.False(Traits(new() { DisplayName = name }).HasFlag(ProgramTraits.System), name);

    [Fact]
    public void SystemComponent_IsHiddenAndNoLeftoverSearch_ButNotSystem() // AC-9
    {
        var traits = Traits(new() { DisplayName = "Ordinary", SystemComponent = true });

        Assert.True(traits.HasFlag(ProgramTraits.Hidden));
        Assert.True(traits.HasFlag(ProgramTraits.NoLeftoverSearch));
        Assert.False(traits.HasFlag(ProgramTraits.System));
    }

    [Theory]
    [InlineData("2026-11-30", true)] // AC-18: today - 7, inclusive
    [InlineData("2026-11-29", false)]
    [InlineData(null, false)]
    public void New_IsInstallDateWithinSevenDays(string? date, bool expected) =>
        Assert.Equal(expected, Traits(new() { DisplayName = "A", InstallDate = date is null ? null : DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture) })
            .HasFlag(ProgramTraits.New));

    [Fact]
    public void BrokenFollowsMissingPath_GameFlagsAreNeverSet()
    {
        var broken = Classify(new() { DisplayName = "A", InstallLocation = new RegText(@"C:\Gone\App", false) });
        var fine = Classify(new() { DisplayName = "A" });

        Assert.True(broken.Traits.HasFlag(ProgramTraits.Broken));
        Assert.Equal(InstallPathState.Missing, broken.PathState);
        Assert.Equal(ProgramTraits.None, fine.Traits & (ProgramTraits.Game | ProgramTraits.Launcher | ProgramTraits.AntiCheat | ProgramTraits.Broken));
    }
}
