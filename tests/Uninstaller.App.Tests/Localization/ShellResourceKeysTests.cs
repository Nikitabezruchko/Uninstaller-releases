namespace Uninstaller.App.Tests.Localization;

/// <summary>F-013 AC-9, F-014 AC-10, F-086: the keys of the window, dialog, error and startup texts exist in both languages (parity itself: ResourceParityTests).</summary>
public sealed class ShellResourceKeysTests
{
    public static TheoryData<string> Keys =>
    [
        "Window.Minimize", "Window.Maximize", "Window.Restore", "Window.Close",
        "Dialog.Ok", "Dialog.Cancel", "Dialog.Close",
        "Error.Title", "Error.Message", "Error.LogsPath", "Error.OpenLogs", "Error.Close",
        "Startup.LaunchBlocked", "Startup.Failure", "Startup.Visibility", "Startup.UnknownAccount",
        "Startup.OtherAdministrator", "Startup.Understood",
    ];

    [Theory]
    [MemberData(nameof(Keys))]
    public void Key_HasNonEmptyTextInEnglishAndRussian(string key)
    {
        var en = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.resx");
        var ru = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.ru.resx");

        Assert.False(string.IsNullOrWhiteSpace(en.GetValueOrDefault(key)), $"en: {key}");
        Assert.False(string.IsNullOrWhiteSpace(ru.GetValueOrDefault(key)), $"ru: {key}");
    }
}
