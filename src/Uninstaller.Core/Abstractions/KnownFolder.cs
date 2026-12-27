namespace Uninstaller.Core.Abstractions;

/// <summary>Minimal set of known folders (FR-16); features add members as needed. 0 is invalid.</summary>
public enum KnownFolder
{
    Windows = 1,

    /// <summary>Volume root of the system drive, "C:\".</summary>
    SystemDrive,
    ProgramFiles,
    ProgramFilesX86,
    CommonProgramFiles,
    CommonProgramFilesX86,
    ProgramData,

    /// <summary>Root of user profiles, "C:\Users".</summary>
    UserProfiles,
    UserProfile,
    RoamingAppData,
    LocalAppData,
    LocalAppDataLow,
    UserTemp,
    Documents,
    Desktop,
    PublicDesktop,
    Downloads,
    StartMenu,
    StartMenuPrograms,
    CommonStartMenu,
    CommonStartMenuPrograms,

    /// <summary>Folder the application runs from.</summary>
    ApplicationDirectory,

    // ---- P-03 (F-008 FR-9): may be null on a real system (e.g. OneDrive not configured) ----
    Startup,
    CommonStartup,
    PublicDocuments,
    SavedGames,
    Music,
    Pictures,
    Videos,
    Favorites,
    Links,
    Contacts,

    /// <summary>FOLDERID_SavedSearches.</summary>
    Searches,
    Templates,
    SendTo,
    Recent,
    OneDrive,
}
