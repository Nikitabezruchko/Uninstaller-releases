using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Inspect;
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
        var program = Make(d => d, traits, path);

        Assert.Equal(expected, InspectorFacts.BadgeKeyOf(program));
        Assert.Equal(_ru[expected], InspectorFacts.From(program, _ru).Badge);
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

    /// <summary>Whole calendar days, not 24-hour spans: a program started late yesterday was started "yesterday".</summary>
    [Theory]
    [InlineData("2026-12-25T08:00", "сегодня")]
    [InlineData("2026-12-26T09:00", "сегодня")]
    [InlineData("2026-12-24T23:59", "вчера")]
    [InlineData("2026-12-20T12:00", "5 дн. назад")]
    [InlineData("2026-11-25T12:00", "30 дн. назад")]
    [InlineData("2026-11-24T12:00", "1 мес. назад")]
    [InlineData("2025-12-26T12:00", "12 мес. назад")]
    [InlineData("2025-12-25T12:00", "1 г. назад")]
    [InlineData(null, "—")]
    public void LastUsed_IsSaidInWords(string? used, string expected)
    {
        DateTimeOffset? last = used is null ? null : new DateTimeOffset(DateTime.Parse(used, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal));
        var now = new DateTimeOffset(new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Local));

        var facts = InspectorFacts.From(Make(d => d), _ru, insight: new ProgramInsight(false, null, last), now: now);

        Assert.Equal(expected, Value(facts, _ru["Inspector.Metric.LastUsed"]));
    }

    [Fact]
    public void Signature_IsShownOnlyAfterACheck()
    {
        string? Signature(ProgramInsight? insight) => InspectorFacts.From(Make(d => d), _ru, insight: insight).Signature;

        Assert.Null(Signature(null));
        Assert.Null(Signature(new ProgramInsight(false, null, null)));
        Assert.Equal(_ru["Inspector.Signature.None"], Signature(new ProgramInsight(true, null, null)));
        Assert.Contains("Contoso Ltd.", Signature(new ProgramInsight(true, "Contoso Ltd.", null)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(InstallerType.Scoop, "Scoop")]
    [InlineData(InstallerType.Chocolatey, "Chocolatey")]
    public void PackageManagers_AreNamedAsTheInstaller(InstallerType type, string expected) =>
        Assert.Contains(expected, Value(InspectorFacts.From(Make(d => d with { InstallerType = type }), _ru), "Установщик"), StringComparison.Ordinal);
}
