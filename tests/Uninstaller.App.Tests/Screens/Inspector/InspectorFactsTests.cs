using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Inspector;

/// <summary>F-025 AC-2…AC-6, AC-19: the texts of the panel (pure function of the program).</summary>
[Collection(CultureCollection.Name)]
public sealed class InspectorFactsTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly LocalizationService _ru = Localizer(AppLanguage.Ru);

    public void Dispose() => _culture.Dispose();

    private static InstalledProgram Make(Func<ProgramData, ProgramData> data, ProgramTraits traits = ProgramTraits.None, InstallPathState path = InstallPathState.NoPaths) =>
        InspectorRig.Program("p", d => data(d), traits) with { PathState = path };

    private static string? Value(InspectorFacts facts, string label) => facts.Metrics.FirstOrDefault(m => m.Label == label)?.Value;

    [Fact]
    public void MachineProgram_AllFieldsFilled_AC2()
    {
        var p = Make(d => d with
        {
            Version = "1.2.3", SizeBytes = 1_610_612_736, InstallDate = new DateOnly(2024, 3, 15), Architecture = ProgramArchitecture.X64,
            Scope = InstallScope.Machine, QuietUninstallString = new RegText("x /S", false), InstallLocation = new RegText(@"C:\Apps\Foo", false),
        });

        var facts = InspectorFacts.From(p, _ru, new InstallerInfo(InstallerFamily.Unknown, true));

        Assert.Equal("1.2.3", Value(facts, "Версия"));
        Assert.Equal("1,5 ГБ", Value(facts, "Размер"));
        Assert.Equal("15.03.2024", Value(facts, "Дата установки"));
        Assert.Equal("Не определён", Value(facts, "Установщик"));
        Assert.Equal(4, facts.Metrics.Count); // no bitness, scope or quiet removal (user decision 2026-12-24)
        Assert.Equal(@"C:\Apps\Foo", facts.FolderText);
    }

    [Fact]
    public void UserProgramWithoutData_ShowsDashes_AC3()
    {
        var facts = InspectorFacts.From(Make(d => d with { Scope = InstallScope.CurrentUser }), _ru);

        Assert.Equal(("—", "—"), (Value(facts, "Версия"), Value(facts, "Дата установки")));
        Assert.Equal("—", facts.FolderText);
        Assert.Null(facts.FolderFull);
    }

    [Fact]
    public void Msi_ShowsTheState_OthersDoNot_AC4()
    {
        var msi = InspectorFacts.From(Make(d => d with { InstallerType = InstallerType.Msi, MsiState = MsiRegistration.NotRegistered }), _ru);
        var other = InspectorFacts.From(Make(d => d), _ru);

        Assert.Equal("MSI", Value(msi, "Установщик"));
        Assert.Equal("Не зарегистрирован", Value(msi, "Состояние MSI"));
        Assert.Null(Value(other, "Состояние MSI"));
    }

    [Fact]
    public void Store_Badge_AndInstaller_AC5()
    {
        var facts = InspectorFacts.From(Make(d => d with { InstallerType = InstallerType.Store }), _ru);

        Assert.Equal("Microsoft Store", facts.Badge);
        Assert.Equal("Microsoft Store", Value(facts, "Установщик"));
    }

    [Theory]
    [InlineData(ProgramTraits.Broken, InstallPathState.Missing, "Inspector.Badge.Missing")]
    [InlineData(ProgramTraits.System | ProgramTraits.Broken, InstallPathState.NoPaths, "Inspector.Badge.Missing")]
    [InlineData(ProgramTraits.System | ProgramTraits.Hidden, InstallPathState.NoPaths, "Inspector.Badge.System")]
    [InlineData(ProgramTraits.Hidden, InstallPathState.NoPaths, "Inspector.Badge.Hidden")]
    [InlineData(ProgramTraits.None, InstallPathState.Present, "Inspector.Badge.Program")]
    public void Badge_IsTheFirstApplicable_AC6(ProgramTraits traits, InstallPathState path, string expected)
    {
        Assert.Equal(expected, InspectorFacts.From(Make(d => d, traits, path), _ru).BadgeKey);
    }

    [Fact]
    public void LongFolder_IsShownInFull_AC19()
    {
        var path = @"C:\" + new string('a', 98) + @"\" + new string('b', 98);

        var facts = InspectorFacts.From(Make(d => d with { InstallLocation = new RegText(path, false) }), _ru);

        Assert.Equal(200, path.Length);
        Assert.Equal(path, facts.FolderText);
        Assert.Equal(path, facts.FolderFull);
    }

    [Fact]
    public void PublisherEmpty_IsNull_NameIsKept()
    {
        var facts = InspectorFacts.From(Make(d => d with { Publisher = "  " }), _ru);

        Assert.Null(facts.Publisher);
        Assert.Equal("p", facts.Name);
    }
}
