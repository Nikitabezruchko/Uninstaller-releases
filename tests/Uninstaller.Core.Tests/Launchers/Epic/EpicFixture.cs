using Uninstaller.Core.Launchers.Epic;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Epic;

/// <summary>An Epic Games Launcher on the fake system (S-17: nothing real is read or started).</summary>
internal static class EpicFixture
{
    public const string Folder = @"C:\Program Files (x86)\Epic Games\Launcher";
    public const string Exe = Folder + @"\Portal\Binaries\Win64\EpicGamesLauncher.exe";
    public const string Data = @"C:\ProgramData\Epic\EpicGamesLauncher";
    public const string Manifests = Data + @"\Data\Manifests";

    public static EpicProvider Provider(FakeSystem system, ListLogger<EpicProvider>? log = null) =>
        new(system.Registry, system.FileSystem, system.Environment, log ?? new ListLogger<EpicProvider>());

    public static void Install(FakeSystem system) => system.FileSystem.AddFile(Exe).AddDirectory(Manifests);

    /// <summary>A manifest file; <paramref name="categories"/> is a JSON array text.</summary>
    public static void AddManifest(FakeSystem system, string app, string name, string location, bool incomplete = false, string? main = null,
        string categories = "[\"public\",\"games\",\"applications\"]") =>
        system.FileSystem.AddFile($@"{Manifests}\{app}.item", Json(app, name, location, incomplete, main, categories));

    public static string Json(string app, string name, string location, bool incomplete = false, string? main = null, string categories = "[\"public\",\"games\"]") =>
        $$"""
        {"FormatVersion":0,"AppName":"{{app}}","DisplayName":"{{name}}","InstallLocation":"{{location.Replace(@"\", @"\\")}}",
         "bIsIncompleteInstall":{{(incomplete ? "true" : "false")}},"MainGameAppName":"{{main ?? app}}","AppCategories":{{categories}},"InstallSize":1234}
        """;
}
