using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>A shared data folder of a Steam emulator: a known folder + a relative path (F-072 FR-2).</summary>
public sealed record EmulatorFolder(KnownFolder Base, string Relative);

/// <summary>
/// F-072 FR-2 (S-02): the ONLY shared folders of Steam emulators that are looked at. Data, extendable without a change of logic.
/// The folders themselves (and the containers above the groups) are protected by S-03 — only a subfolder named after an AppID is a candidate.
/// </summary>
public static class SteamEmulatorFolders
{
    /// <summary>Folders whose direct subfolders are named by AppID.</summary>
    public static IReadOnlyList<EmulatorFolder> All { get; } =
    [
        new(KnownFolder.RoamingAppData, "Goldberg SteamEmu Saves"),
        new(KnownFolder.RoamingAppData, "CODEX"),
        new(KnownFolder.RoamingAppData, "SmartSteamEmu"),
        new(KnownFolder.RoamingAppData, "EMPRESS"),
        new(KnownFolder.ProgramData, @"Steam\CODEX"),
        new(KnownFolder.ProgramData, @"Steam\RUNE"),
        new(KnownFolder.ProgramData, @"Steam\RLD!"),
        new(KnownFolder.PublicDocuments, @"Steam\CODEX"),
        new(KnownFolder.PublicDocuments, @"Steam\RUNE"),
        new(KnownFolder.PublicDocuments, @"Steam\RLD!"),
    ];

    /// <summary>Folders above the groups ("...\Steam"): never candidates either.</summary>
    public static IReadOnlyList<EmulatorFolder> Containers { get; } =
    [
        new(KnownFolder.ProgramData, "Steam"),
        new(KnownFolder.PublicDocuments, "Steam"),
    ];
}
