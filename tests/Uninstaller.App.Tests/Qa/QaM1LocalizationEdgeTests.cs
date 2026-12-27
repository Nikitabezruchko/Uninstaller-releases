using System.Resources;
using Uninstaller.App.Localization;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Qa;

/// <summary>M-1 QA: extreme values in the localizer must never throw.</summary>
[Collection(CultureCollection.Name)]
public sealed class QaM1LocalizationEdgeTests : IDisposable
{
    private readonly CultureScope _culture = new();

    public void Dispose() => _culture.Dispose();

    private static LocalizationService Create(AppLanguage language)
    {
        var service = new LocalizationService(
            new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), new ListLogger());
        service.Apply(language);
        return service;
    }

    [Theory]
    [InlineData(AppLanguage.Ru)]
    [InlineData(AppLanguage.En)]
    public void ExtremeValues_NeverThrow(AppLanguage language)
    {
        var service = Create(language);

        Assert.NotEmpty(service.FormatSize(long.MaxValue));
        Assert.NotEmpty(service.FormatSize(long.MinValue));
        Assert.NotEmpty(service.Plural("Programs.Count", long.MaxValue));
        Assert.NotEmpty(service.Plural("Programs.Count", long.MinValue));
        Assert.NotEmpty(service.FormatDate(DateTime.MinValue));
        Assert.NotEmpty(service.FormatDate(DateTime.MaxValue));
        Assert.NotEmpty(service.FormatDateTime(DateTime.MaxValue));
        Assert.NotEmpty(service.Format("MainWindow.Title", null, "x", 1));
    }

    [Fact]
    public void NullOrEmptyKey_DoesNotCrashTheUi()
    {
        var service = Create(AppLanguage.En);

        Assert.NotNull(service[""]);
        Assert.NotNull(service["No.Such.Key.中"]);
    }
}
