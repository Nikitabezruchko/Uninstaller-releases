using System.Text.RegularExpressions;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Categories;

/// <summary>
/// P-78: drivers, runtimes and other parts that are not applications, told by name. Display only ("Applications" in the
/// side menu) — nothing here affects a removal (S-15). The rules are narrow on purpose: an application left in the list
/// is better than one hidden ("Driver Booster" is an application).
/// </summary>
internal static partial class ComponentRules
{
    public static bool IsComponent(InstalledProgram program)
    {
        var data = program.Data;
        if (data.InstallerType == InstallerType.Store || program.SourceId == "store")
        {
            var family = data.PackageFamilyName;
            return family is not null && StoreComponent().IsMatch(family.Split('_')[0]);
        }

        var name = program.DisplayName;
        return Driver().IsMatch(name) || Runtime().IsMatch(name) || Part().IsMatch(name) || IsGigabytePart(name, data.Publisher);
    }

    private static bool IsGigabytePart(string name, string? publisher) =>
        publisher?.StartsWith("GIGABYTE", StringComparison.OrdinalIgnoreCase) == true
        && (name.StartsWith("GBT_", StringComparison.OrdinalIgnoreCase) || name.EndsWith(" Library", StringComparison.OrdinalIgnoreCase));

    // "Driver" only at the end of the name (a version or a note in brackets may follow).
    [GeneratedRegex(@"(\bdrivers?|драйверы?)(\s+HD)?(\s+v?\d[\d.]*)?(\s*\([^)]*\))?\s*$|^Windows Driver Package\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Driver();

    [GeneratedRegex(
        @"\bRedistributable\b|Visual C\+\+.*\bRuntime\b|(\.NET|Windows Desktop|Windows App|WebView2|DirectX|Vulkan)\b.*\bRun[- ]?time\b"
        + @"|^Microsoft (ASP\.NET|\.NET)\b.*\b(Shared Framework|Targeting Pack|Hosting Bundle|Host|SDK|Templates|Toolset)\b"
        + @"|^Java( \d+ Update \d+|\(TM\)| SE Runtime)|\bXNA Framework\b|^Microsoft DirectX\b|^OpenAL\b|\bPhysX\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Runtime();

    [GeneratedRegex(
        @"\bChipset (Device )?Software\b|\bManagement Engine Components\b|\bSerial IO\b|^Intel\b.*\bWireless Bluetooth\b"
        + @"|\bFrameView SDK\b|^Microsoft GameInput\b|^Windows (SDK|Software Development Kit)\b|^vs_|\bCompatibility Fix Database\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Part();

    // Package names are not localized, unlike the names shown in the list.
    [GeneratedRegex(
        @"(Image|Video|Media)Extensions?$|^Microsoft\.(LanguageExperiencePack|WinML\.|VCLibs|NET\.|WindowsAppRuntime|WidgetsPlatformRuntime"
        + @"|Winget\.Source|ApplicationCompatibilityEnhancements|XboxIdentityProvider|Xbox\.TCUI|StorePurchaseApp|XboxSpeechToTextOverlay)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StoreComponent();
}
