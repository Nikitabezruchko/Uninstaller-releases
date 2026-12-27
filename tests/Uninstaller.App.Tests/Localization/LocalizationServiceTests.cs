using System.Globalization;
using System.Resources;
using Uninstaller.App.Localization;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Localization;

/// <summary>F-006 AC-4 .. AC-9 on own LocalizationService instances (Apply changes the process culture defaults: restored).</summary>
[Collection(CultureCollection.Name)]
public sealed class LocalizationServiceTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly ListLogger _logger = new();

    public void Dispose() => _culture.Dispose();

    [Fact]
    public void Default_EnglishCulture_AppStrings()
    {
        var service = Create();

        Assert.Equal("en-US", service.Culture.Name);
        Assert.Equal("Uninstaller", service["MainWindow.Title"]);
    }

    [Theory]
    [InlineData(AppLanguage.Ru, 1_610_612_736L, "1,5 ГБ")]
    [InlineData(AppLanguage.Ru, 0L, "0 Б")]
    [InlineData(AppLanguage.Ru, 512L, "512 Б")]
    [InlineData(AppLanguage.Ru, 1_024L, "1,0 КБ")]
    [InlineData(AppLanguage.En, 1_610_612_736L, "1.5 GB")]
    [InlineData(AppLanguage.En, 0L, "0 B")]
    [InlineData(AppLanguage.En, 512L, "512 B")]
    [InlineData(AppLanguage.En, 1_024L, "1.0 KB")]
    [InlineData(AppLanguage.En, 1_048_575L, "1.0 MB")]
    [InlineData(AppLanguage.En, 1L << 52, "4096.0 TB")]
    public void FormatSize_AC4(AppLanguage language, long bytes, string expected)
    {
        var service = Create(language);

        Assert.Equal(expected, service.FormatSize(bytes));
    }

    [Fact]
    public void FormatSize_Negative_Dash_Warning()
    {
        var service = Create();

        Assert.Equal("—", service.FormatSize(-1));
        Assert.Single(_logger.Warnings);
    }

    [Theory]
    [InlineData(1, "1 программа")]
    [InlineData(2, "2 программы")]
    [InlineData(5, "5 программ")]
    [InlineData(11, "11 программ")]
    [InlineData(21, "21 программа")]
    [InlineData(22, "22 программы")]
    [InlineData(111, "111 программ")]
    [InlineData(112, "112 программ")]
    [InlineData(0, "0 программ")]
    public void Plural_Russian_ThreeForms_AC5(long count, string expected) =>
        Assert.Equal(expected, Create(AppLanguage.Ru).Plural("Programs.Count", count));

    [Theory]
    [InlineData(1, "1 program")]
    [InlineData(2, "2 programs")]
    [InlineData(5, "5 programs")]
    [InlineData(21, "21 programs")]
    public void Plural_English_TwoForms_AC5(long count, string expected) =>
        Assert.Equal(expected, Create(AppLanguage.En).Plural("Programs.Count", count));

    [Fact]
    public void FormatDate_ShortPatternOfLanguage_AC6()
    {
        var date = new DateTime(2026, 12, 7, 14, 5, 0, DateTimeKind.Local);

        Assert.Equal("07.12.2026", Create(AppLanguage.Ru).FormatDate(date));
        Assert.Equal("12/7/2026", Create(AppLanguage.En).FormatDate(date));
        Assert.Equal("07.12.2026 14:05", Create(AppLanguage.Ru).FormatDateTime(date));
        // ICU may put a narrow no-break space before AM/PM.
        Assert.Equal("12/7/2026 2:05 PM", Create(AppLanguage.En).FormatDateTime(date).Replace(' ', ' '));
    }

    [Fact]
    public void KeyOnlyInEnglish_RussianFallsBackToEnglish_AC7()
    {
        var service = CreateTest(AppLanguage.Ru);

        Assert.Equal("Only in English", service["Only.English"]);
        Assert.Equal("Русский оба", service["Both"]);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public void MissingKey_Placeholder_OneWarning_AC8()
    {
        var service = CreateTest(AppLanguage.Ru);

        Assert.Equal("[No.Such.Key]", service["No.Such.Key"]);
        Assert.Equal("[No.Such.Key]", service["No.Such.Key"]);
        Assert.Single(_logger.Warnings);
    }

    [Fact]
    public void ArgumentCountMismatch_TemplateAsIs_Warning_AC9()
    {
        var service = CreateTest(AppLanguage.En);

        Assert.Equal("{0} and {1}", service.Format("Template.Two", "one"));
        Assert.Single(_logger.Warnings);
        Assert.Equal("1 and 2", service.Format("Template.Two", 1, 2));
    }

    // The text comes from the satellite assembly of the language, not from the English fallback.
    [Theory]
    [InlineData(AppLanguage.De, "Einstellungen", "0 Programme", "1 Programm")]
    [InlineData(AppLanguage.Es, "Ajustes", "0 programas", "1 programa")]
    [InlineData(AppLanguage.Fr, "Paramètres", "0 programme", "1 programme")]
    [InlineData(AppLanguage.Uk, "Налаштування", "0 програм", "1 програма")]
    public void NewLanguages_TextsAndPlurals(AppLanguage language, string settings, string none, string one)
    {
        var l = Create(language);

        Assert.Equal(settings, l["Settings.Title"]);
        Assert.Equal(none, l.Plural("Programs.Count", 0));
        Assert.Equal(one, l.Plural("Programs.Count", 1));
    }

    [Theory]
    [InlineData(3, "3 програми")]
    [InlineData(5, "5 програм")]
    [InlineData(12, "12 програм")]
    [InlineData(21, "21 програма")]
    public void Ukrainian_PluralsLikeRussian(long count, string expected) =>
        Assert.Equal(expected, Create(AppLanguage.Uk).Plural("Programs.Count", count));

    [Fact]
    public void FormatEnum_ByConvention()
    {
        Assert.Equal("Как в Windows", Create(AppLanguage.Ru).FormatEnum(AppTheme.System));
        Assert.Equal("Same as Windows", Create(AppLanguage.En).FormatEnum(AppTheme.System));
    }

    [Fact]
    public void Apply_RaisesIndexerChange_SwitchesCulture()
    {
        var service = Create(AppLanguage.Ru);
        var changed = new List<string?>();
        service.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        service.Apply(AppLanguage.En);

        Assert.Contains("Item[]", changed);
        Assert.Equal("en-US", service.Culture.Name);
        Assert.Equal("en-US", CultureInfo.DefaultThreadCurrentUICulture!.Name);
        Assert.Equal("Uninstaller", service["MainWindow.Title"]);
    }

    private LocalizationService Create(AppLanguage? language = null) =>
        Apply(new LocalizationService(new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), _logger), language);

    private LocalizationService CreateTest(AppLanguage language) =>
        Apply(new LocalizationService(new ResourceManager("Uninstaller.App.Tests.Localization.TestStrings", typeof(LocalizationServiceTests).Assembly), _logger), language);

    private static LocalizationService Apply(LocalizationService service, AppLanguage? language)
    {
        if (language is { } value)
        {
            service.Apply(value);
        }

        return service;
    }
}

/// <summary>Tests that change the process culture run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CultureCollection
{
    public const string Name = "Process culture";
}

/// <summary>Restores the thread and default cultures changed by LocalizationService.Apply.</summary>
internal sealed class CultureScope : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo? _defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
    private readonly CultureInfo? _defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _uiCulture;
        CultureInfo.DefaultThreadCurrentCulture = _defaultCulture;
        CultureInfo.DefaultThreadCurrentUICulture = _defaultUiCulture;
    }
}
