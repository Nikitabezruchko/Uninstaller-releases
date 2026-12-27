using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Safety;

/// <summary>How a protected location is protected (F-008 FR-9, FR-10).</summary>
internal enum ProtectionScope
{
    /// <summary>The path and every ancestor; contents are allowed unless protected otherwise (FR-9).</summary>
    SelfAndAncestors,

    /// <summary>The path, everything inside and every ancestor (FR-10).</summary>
    Tree,

    /// <summary>The path and each of its direct children as <see cref="SelfAndAncestors"/> (every user profile).</summary>
    ChildrenOf,
}

/// <summary>
/// One row of the table: either a known folder (actual location, optionally + a relative sub path), or — when
/// <see cref="Base"/> is null — a relative path below the root of EVERY volume (a segment ending with '*' — any name starting with
/// the text before it: "$*", "regid.*").
/// </summary>
internal sealed record ProtectedLocation(KnownFolder? Base, string? Relative, ProtectionScope Scope, bool Required);

/// <summary>
/// The data of S-03 (NFR-2): what is protected and how. Matching lives in <see cref="ProtectedPathSet"/>. Adding a row needs no
/// logic change. Both the actual location of a known folder (moved by the user) and the standard one are protected.
/// Required rows: if the folder cannot be determined, every file target is rejected (FR-14).
/// </summary>
internal static class ProtectedLocations
{
    public const string AnyDollarSegment = "$*";

    /// <summary>Any one segment (the prefix form with an empty prefix).</summary>
    private const string AnySegment = "*";

    public static IReadOnlyList<ProtectedLocation> All { get; } =
    [
        // Windows.
        Known(KnownFolder.Windows, ProtectionScope.Tree, required: true),
        OnEveryVolume("Windows", ProtectionScope.Tree),
        OnEveryVolume("Windows.old", ProtectionScope.Tree),

        OnEveryVolume("PerfLogs", ProtectionScope.Tree),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: @"Programs\Common"),

        // Program Files and Common Files.
        OnEveryVolume("Program Files (Arm)", ProtectionScope.SelfAndAncestors),
        .. WindowsComponents(),
        Known(KnownFolder.ProgramFiles, ProtectionScope.SelfAndAncestors, required: true),
        Known(KnownFolder.ProgramFilesX86, ProtectionScope.SelfAndAncestors, required: true),
        OnEveryVolume("Program Files", ProtectionScope.SelfAndAncestors),
        OnEveryVolume("Program Files (x86)", ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.CommonProgramFiles, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.CommonProgramFilesX86, ProtectionScope.SelfAndAncestors),
        OnEveryVolume(@"Program Files\Common Files", ProtectionScope.SelfAndAncestors),
        OnEveryVolume(@"Program Files (x86)\Common Files", ProtectionScope.SelfAndAncestors),

        // Store applications.
        Known(KnownFolder.ProgramFiles, ProtectionScope.Tree, relative: "WindowsApps"),
        OnEveryVolume(@"Program Files\WindowsApps", ProtectionScope.Tree),
        OnEveryVolume("WindowsApps", ProtectionScope.Tree),

        // ProgramData and the application's data directory.
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, required: true),
        OnEveryVolume("ProgramData", ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.ProgramData, ProtectionScope.Tree, relative: DataDirectory.FolderName),

        // Profiles: the root and every profile (all users, Public, Default).
        Known(KnownFolder.UserProfiles, ProtectionScope.ChildrenOf, required: true),
        OnEveryVolume("Users", ProtectionScope.ChildrenOf),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, required: true),
        .. OtherProfiles(),

        // Settings of cross-platform programs, shared by all of them; a program's own subfolder stays removable (F-029 FR-1b).
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: ".config"),

        // AppData.
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: "AppData"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, required: true),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, required: true),
        Known(KnownFolder.LocalAppDataLow, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: @"AppData\Roaming"),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: @"AppData\Local"),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: @"AppData\LocalLow"),

        // Temp.
        Known(KnownFolder.UserTemp, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "Temp"),

        // Folders of the user: actual and standard locations.
        .. UserFolder(KnownFolder.Documents, "Documents"),
        .. UserFolder(KnownFolder.Desktop, "Desktop"),
        .. UserFolder(KnownFolder.Downloads, "Downloads"),
        .. UserFolder(KnownFolder.SavedGames, "Saved Games"),
        // F-071: the root of the game saves in Documents is protected (a game's own folder inside stays allowed).
        Known(KnownFolder.Documents, ProtectionScope.SelfAndAncestors, relative: "My Games"),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: @"Documents\My Games"),
        // F-072 FR-2, FR-3: shared folders of Steam emulators (and their containers) are never targets; only a subfolder named by an AppID is.
        .. SteamEmulatorFolders.All.Concat(SteamEmulatorFolders.Containers).Select(f => Known(f.Base, ProtectionScope.SelfAndAncestors, relative: f.Relative)),
        .. UserFolder(KnownFolder.Music, "Music"),
        .. UserFolder(KnownFolder.Pictures, "Pictures"),
        .. UserFolder(KnownFolder.Videos, "Videos"),
        .. UserFolder(KnownFolder.Favorites, "Favorites"),
        .. UserFolder(KnownFolder.Links, "Links"),
        .. UserFolder(KnownFolder.Contacts, "Contacts"),
        .. UserFolder(KnownFolder.Searches, "Searches"),
        .. UserFolder(KnownFolder.OneDrive, "OneDrive"),

        // Start menu of the user.
        Known(KnownFolder.StartMenu, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.StartMenuPrograms, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.Startup, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.Templates, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.SendTo, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.Recent, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu\Programs"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu\Programs\Startup"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Templates"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\SendTo"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Recent"),

        // Common (all users).
        Known(KnownFolder.CommonStartMenu, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.CommonStartMenuPrograms, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.CommonStartup, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.PublicDesktop, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.PublicDocuments, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu"),
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu\Programs"),
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\Windows\Start Menu\Programs\Startup"),
        Known(KnownFolder.UserProfiles, ProtectionScope.SelfAndAncestors, relative: @"Public\Desktop"),
        Known(KnownFolder.UserProfiles, ProtectionScope.SelfAndAncestors, relative: @"Public\Documents"),

        // Folders shared by many programs / Windows.
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "Programs"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "Packages"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "Microsoft"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: @"Microsoft\WindowsApps"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.SelfAndAncestors, relative: "Microsoft"),
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, relative: "Microsoft"),

        // Keys, certificates, saved passwords and system data of Windows inside the shared "Microsoft" folders. ChildrenOf: every folder
        // right below is a store of Windows (Start Menu, WER, AppRepository, ...); what programs put deeper stays removable.
        Known(KnownFolder.ProgramData, ProtectionScope.ChildrenOf, relative: @"Microsoft\Windows"),
        Known(KnownFolder.RoamingAppData, ProtectionScope.ChildrenOf, relative: @"Microsoft\Windows"),
        .. Stores(KnownFolder.ProgramData, @"Microsoft\", "Crypto", "Protect", "Vault", "Windows Defender",
            "Windows Defender Advanced Threat Protection", "Windows NT", "Windows Security Health", "Network", "Wlansvc", "WwanSvc", "Diagnosis",
            "Group Policy", "IdentityCRL", "NetFramework", "Provisioning", "Search", "DRM", @"Windows\AppRepository", @"Windows\WER",
            @"Windows\Caches", @"Windows\ClipSVC", @"Windows\SystemData"),
        .. Stores(KnownFolder.RoamingAppData, @"Microsoft\", "Crypto", "Protect", "Credentials", "Vault", "SystemCertificates"),
        .. Stores(KnownFolder.LocalAppData, @"Microsoft\", "Windows", "Credentials", "Vault", "TokenBroker", "IdentityCache", "OneAuth"),
        .. Stores(KnownFolder.ProgramData, string.Empty, "ssh", "USOPrivate", "USOShared"),
        .. Stores(KnownFolder.LocalAppData, string.Empty, "Comms", "ConnectedDevicesPlatform"),
        Known(KnownFolder.ProgramData, ProtectionScope.SelfAndAncestors, relative: "Packages"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "Publishers"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "D3DSCache"),

        // Stores of installers and of Windows licensing, shared by every product (P-12 safety O-3).
        Known(KnownFolder.ProgramData, ProtectionScope.Tree, relative: "Package Cache"),
        OnEveryVolume(@"ProgramData\Package Cache", ProtectionScope.Tree),
        Known(KnownFolder.LocalAppData, ProtectionScope.Tree, relative: "Package Cache"),
        OnEveryVolume(@"ProgramData\regid.*", ProtectionScope.Tree),

        // Shared by all programs of the user; a program's own mirror inside VirtualStore stays removable (F-029 AC-20).
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "CrashDumps"),
        Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: "VirtualStore"),
        .. new[] { "Program Files", "Program Files (x86)", @"Program Files\Common Files", @"Program Files (x86)\Common Files", "ProgramData" }
            .Select(name => Known(KnownFolder.LocalAppData, ProtectionScope.SelfAndAncestors, relative: @"VirtualStore\" + name)),
        Known(KnownFolder.LocalAppData, ProtectionScope.Tree, relative: @"VirtualStore\Windows"),

        // Service folders in the root of every volume ("$*": $UninstallerQuarantine, $Recycle.Bin, $WinREAgent, ...).
        OnEveryVolume("System Volume Information", ProtectionScope.Tree),
        OnEveryVolume("Recovery", ProtectionScope.Tree),
        OnEveryVolume("Boot", ProtectionScope.Tree),
        OnEveryVolume("EFI", ProtectionScope.Tree),
        OnEveryVolume("Config.Msi", ProtectionScope.Tree),
        OnEveryVolume(AnyDollarSegment, ProtectionScope.Tree),

        // The folder the application runs from.
        Known(KnownFolder.ApplicationDirectory, ProtectionScope.Tree, required: true),
    ];

    private static IEnumerable<ProtectedLocation> WindowsComponents()
    {
        // Also the runtimes every program shares (.NET, MSBuild, WebView2 — S-15: only their own uninstaller).
        foreach (var name in new[] { "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows Mail", "Windows Media Player",
            "Windows Multimedia Platform", "Windows NT", "Windows Photo Viewer", "Windows Portable Devices", "Windows Security", "Windows Sidebar",
            "WindowsPowerShell", "Internet Explorer", "Hyper-V", "Microsoft Update Health Tools", "Uninstall Information", "dotnet", "MSBuild",
            "Reference Assemblies", @"Microsoft\EdgeWebView", @"Microsoft\EdgeCore", @"Microsoft\EdgeUpdate",
            @"Common Files\microsoft shared", @"Common Files\System", @"Common Files\Services", "ModifiableWindowsApps", "WindowsApps" })
        {
            yield return Known(KnownFolder.ProgramFiles, ProtectionScope.Tree, relative: name);
            yield return Known(KnownFolder.ProgramFilesX86, ProtectionScope.Tree, relative: name);
            yield return OnEveryVolume(@"Program Files\" + name, ProtectionScope.Tree);
            yield return OnEveryVolume(@"Program Files (x86)\" + name, ProtectionScope.Tree);
            yield return OnEveryVolume(@"Program Files (Arm)\" + name, ProtectionScope.Tree);
        }
    }

    /// <summary>
    /// The containers of EVERY profile, not only of the user of the process: a machine-wide record may point into the profile of another user
    /// (the application elevated by another administrator). Their folders of programs stay judged by S-05, S-06, S-10.
    /// </summary>
    private static IEnumerable<ProtectedLocation> OtherProfiles()
    {
        const string profile = @"Users\" + AnySegment + @"\";
        foreach (var name in new[]
        {
            @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", @"AppData\Local\Programs\Common", @"AppData\Local\Packages",
            @"AppData\Local\Temp", @"AppData\Local\Microsoft", @"AppData\LocalLow", @"Documents\My Games", "Desktop", "Downloads", "Saved Games",
            "Music", "Pictures", "Videos", "Favorites", "Links", "Contacts", "Searches", "OneDrive", ".config",
        })
        {
            yield return OnEveryVolume(profile + name, ProtectionScope.SelfAndAncestors); // ancestors: AppData, Local, Roaming, Documents, ...
        }

        foreach (var name in new[]
        {
            @"AppData\Local\Package Cache", @"AppData\Local\Microsoft\Windows", @"AppData\Local\Microsoft\Credentials", @"AppData\Local\Microsoft\Vault",
            @"AppData\Roaming\Microsoft\Crypto", @"AppData\Roaming\Microsoft\Protect", @"AppData\Roaming\Microsoft\Credentials",
            @"AppData\Roaming\Microsoft\Vault", @"AppData\Roaming\Microsoft\SystemCertificates",
        })
        {
            yield return OnEveryVolume(profile + name, ProtectionScope.Tree);
        }
    }

    private static IEnumerable<ProtectedLocation> Stores(KnownFolder folder, string prefix, params string[] names) =>
        names.Select(name => Known(folder, ProtectionScope.Tree, relative: prefix + name));

    private static ProtectedLocation Known(KnownFolder folder, ProtectionScope scope, bool required = false, string? relative = null) =>
        new(folder, relative, scope, required);

    private static ProtectedLocation OnEveryVolume(string relative, ProtectionScope scope) => new(null, relative, scope, Required: false);

    private static ProtectedLocation[] UserFolder(KnownFolder folder, string standardName) =>
    [
        Known(folder, ProtectionScope.SelfAndAncestors),
        Known(KnownFolder.UserProfile, ProtectionScope.SelfAndAncestors, relative: standardName),
    ];
}
