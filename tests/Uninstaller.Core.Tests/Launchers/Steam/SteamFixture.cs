using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers.Steam;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Steam;

/// <summary>A Steam installation on the fake system (S-17: nothing real is read or started).</summary>
internal static class SteamFixture
{
    public const string Dir = @"C:\Program Files (x86)\Steam";
    public const string Exe = Dir + @"\steam.exe";
    public const string Lib2 = @"D:\SteamLibrary";

    public static SteamProvider Provider(FakeSystem system, ListLogger<SteamProvider>? log = null) =>
        new(system.Registry, system.FileSystem, system.Environment, log ?? new ListLogger<SteamProvider>());

    /// <summary>steam.exe, the registry path (with '/', as Steam writes it) and libraryfolders.vdf with the given libraries.</summary>
    public static void Install(FakeSystem system, string? libraryFolders = null, params string[] libraries)
    {
        system.FileSystem.AddFile(Exe).AddDirectory(Dir + @"\steamapps\common");
        system.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Valve\Steam", "SteamPath",
            RegistryValue.String("c:/program files (x86)/steam"));
        system.FileSystem.AddFile(Dir + @"\steamapps\libraryfolders.vdf", libraryFolders ?? LibraryFolders([Dir, .. libraries]));
    }

    public static string LibraryFolders(IEnumerable<string> libraries)
    {
        var blocks = libraries.Select((path, i) => $"\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{path.Replace(@"\", @"\\")}\"\n\t\t\"label\"\t\t\"\"\n\t}}\n");
        return "\"libraryfolders\"\n{\n" + string.Concat(blocks) + "}\n";
    }

    public static string Manifest(string id, string name, string installDir, string flags = "4") =>
        $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{id}\"\n\t\"name\"\t\t\"{name}\"\n\t\"StateFlags\"\t\t\"{flags}\"\n\t\"installdir\"\t\t\"{installDir.Replace(@"\", @"\\")}\"\n\t\"SizeOnDisk\"\t\t\"1000\"\n}}\n";

    /// <summary>A manifest in <c>library\steamapps</c> and the game folder in <c>common</c> (when the name is a plain folder name).</summary>
    public static void AddGame(FakeSystem system, string library, string id, string name, string? installDir = null, string flags = "4")
    {
        installDir ??= name;
        system.FileSystem.AddFile($@"{library}\steamapps\appmanifest_{id}.acf", Manifest(id, name, installDir, flags));
        if (installDir.Length > 0 && installDir.IndexOfAny(['\\', '/', '.']) < 0)
        {
            system.FileSystem.AddDirectory($@"{library}\steamapps\common\{installDir}");
        }
    }
}
