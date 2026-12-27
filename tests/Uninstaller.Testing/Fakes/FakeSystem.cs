using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Three fakes sharing one <see cref="MutationLog"/> and one <see cref="TimeProvider"/> (ADR-009 p.5).</summary>
public sealed class FakeSystem
{
    private const string UninstallKey = @"Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Keys under HKLM\SOFTWARE shared by both views in real Windows (System links from WOW6432Node).</summary>
    private static readonly string[] SharedKeys = [@"Microsoft\Windows\CurrentVersion\App Paths", "RegisteredApplications"];

    /// <summary>Empty world.</summary>
    /// <param name="time">Clock shared by the fakes; <see cref="TestClock.Create"/> if null.</param>
    public FakeSystem(TimeProvider? time = null)
    {
        Mutations = new MutationLog();
        Environment = new FakeSystemEnvironment();
        Registry = new FakeRegistry(Mutations, Environment.CurrentUserSid, time);
        FileSystem = new FakeFileSystem(Mutations, time ?? TestClock.Create());
    }

    public FakeRegistry Registry { get; }

    public FakeFileSystem FileSystem { get; }

    public FakeSystemEnvironment Environment { get; }

    public MutationLog Mutations { get; }

    /// <summary>
    /// Typical Windows 11 world for user <paramref name="userName"/> on a single system volume C:. Known folders exist as
    /// directories and agree with the environment variables. HKLM has Uninstall keys in both views and the WOW64 shared keys
    /// App Paths and RegisteredApplications (one physical key each). Built by setup methods only: <see cref="Mutations"/> is empty.
    /// </summary>
    public static FakeSystem CreateDefault(string userName = "u", TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        if (userName.IndexOfAny(['\\', '/', ':', '%']) >= 0)
        {
            throw new ArgumentException($"Invalid user name '{userName}'.", nameof(userName));
        }

        var system = new FakeSystem(time);
        var profile = $@"C:\Users\{userName}";
        var roaming = $@"{profile}\AppData\Roaming";
        var local = $@"{profile}\AppData\Local";
        var temp = $@"{local}\Temp";

        var folders = new Dictionary<KnownFolder, string>
        {
            [KnownFolder.Windows] = @"C:\Windows",
            [KnownFolder.SystemDrive] = @"C:\",
            [KnownFolder.ProgramFiles] = @"C:\Program Files",
            [KnownFolder.ProgramFilesX86] = @"C:\Program Files (x86)",
            [KnownFolder.CommonProgramFiles] = @"C:\Program Files\Common Files",
            [KnownFolder.CommonProgramFilesX86] = @"C:\Program Files (x86)\Common Files",
            [KnownFolder.ProgramData] = @"C:\ProgramData",
            [KnownFolder.UserProfiles] = @"C:\Users",
            [KnownFolder.UserProfile] = profile,
            [KnownFolder.RoamingAppData] = roaming,
            [KnownFolder.LocalAppData] = local,
            [KnownFolder.LocalAppDataLow] = $@"{profile}\AppData\LocalLow",
            [KnownFolder.UserTemp] = temp,
            [KnownFolder.Documents] = $@"{profile}\Documents",
            [KnownFolder.Desktop] = $@"{profile}\Desktop",
            [KnownFolder.PublicDesktop] = @"C:\Users\Public\Desktop",
            [KnownFolder.Downloads] = $@"{profile}\Downloads",
            [KnownFolder.StartMenu] = $@"{roaming}\Microsoft\Windows\Start Menu",
            [KnownFolder.StartMenuPrograms] = $@"{roaming}\Microsoft\Windows\Start Menu\Programs",
            [KnownFolder.CommonStartMenu] = @"C:\ProgramData\Microsoft\Windows\Start Menu",
            [KnownFolder.CommonStartMenuPrograms] = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs",
            [KnownFolder.ApplicationDirectory] = @"C:\Program Files\Uninstaller",
            [KnownFolder.Startup] = $@"{roaming}\Microsoft\Windows\Start Menu\Programs\Startup",
            [KnownFolder.CommonStartup] = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup",
            [KnownFolder.PublicDocuments] = @"C:\Users\Public\Documents",
            [KnownFolder.SavedGames] = $@"{profile}\Saved Games",
            [KnownFolder.Music] = $@"{profile}\Music",
            [KnownFolder.Pictures] = $@"{profile}\Pictures",
            [KnownFolder.Videos] = $@"{profile}\Videos",
            [KnownFolder.Favorites] = $@"{profile}\Favorites",
            [KnownFolder.Links] = $@"{profile}\Links",
            [KnownFolder.Contacts] = $@"{profile}\Contacts",
            [KnownFolder.Searches] = $@"{profile}\Searches",
            [KnownFolder.Templates] = $@"{roaming}\Microsoft\Windows\Templates",
            [KnownFolder.SendTo] = $@"{roaming}\Microsoft\Windows\SendTo",
            [KnownFolder.Recent] = $@"{roaming}\Microsoft\Windows\Recent",
            [KnownFolder.OneDrive] = $@"{profile}\OneDrive",
        };

        system.Environment.AddVolume(@"C:\", VolumeKind.Fixed, "NTFS", isSystem: true);
        foreach (var (folder, path) in folders)
        {
            system.FileSystem.AddDirectory(path);
            system.Environment.SetKnownFolder(folder, path);
        }

        system.Environment
            .SetVariable("SystemDrive", "C:")
            .SetVariable("SystemRoot", @"C:\Windows")
            .SetVariable("windir", @"C:\Windows")
            .SetVariable("ProgramFiles", @"C:\Program Files")
            .SetVariable("ProgramFiles(x86)", @"C:\Program Files (x86)")
            .SetVariable("ProgramW6432", @"C:\Program Files")
            .SetVariable("CommonProgramFiles", @"C:\Program Files\Common Files")
            .SetVariable("CommonProgramFiles(x86)", @"C:\Program Files (x86)\Common Files")
            .SetVariable("CommonProgramW6432", @"C:\Program Files\Common Files")
            .SetVariable("ProgramData", @"C:\ProgramData")
            .SetVariable("ALLUSERSPROFILE", @"C:\ProgramData")
            .SetVariable("PUBLIC", @"C:\Users\Public")
            .SetVariable("USERPROFILE", profile)
            .SetVariable("USERNAME", userName)
            .SetVariable("HOMEDRIVE", "C:")
            .SetVariable("HOMEPATH", $@"\Users\{userName}")
            .SetVariable("APPDATA", roaming)
            .SetVariable("LOCALAPPDATA", local)
            .SetVariable("TEMP", temp)
            .SetVariable("TMP", temp);

        system.Registry
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"SOFTWARE\{UninstallKey}")
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, $@"SOFTWARE\{UninstallKey}")
            .AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, $@"Software\{UninstallKey}");

        // WOW64 shared keys (Р-1): one physical 64-bit key, reached from the 32-bit view through a System link.
        foreach (var shared in SharedKeys)
        {
            system.Registry
                .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"SOFTWARE\{shared}")
                .AddLink(RegistryHive.LocalMachine, RegistryView.Registry64, $@"SOFTWARE\WOW6432Node\{shared}", $@"\REGISTRY\MACHINE\SOFTWARE\{shared}");
        }

        return system;
    }
}
