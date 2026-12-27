namespace Uninstaller.Core.Programs;

public enum ProgramArchitecture
{
    Unknown = 0,
    X86,
    X64,
    Arm64,
    Neutral,
}

/// <summary>How the program was installed (F-018 FR-5, F-019 FR-4). Unknown until a source or enricher can tell.</summary>
public enum InstallerType
{
    Unknown = 0,
    Msi,
    Store,

    /// <summary>F-091: a package of Scoop or Chocolatey; only the manager removes it.</summary>
    Scoop,
    Chocolatey,
}

/// <summary>Windows Installer's answer for a recognized ProductCode (F-018 FR-3/FR-6). Never makes a program Broken.</summary>
public enum MsiRegistration
{
    NotChecked = 0,
    Registered,
    NotRegistered,
}

/// <summary>State of a Store package (F-019 FR-7). Only <see cref="Unavailable"/> makes the program Broken.</summary>
public enum PackageHealth
{
    Ok = 0,
    Unavailable,
    Corrupted,
    Modified,
    Servicing,
}

/// <summary>Folder-size state (F-020 FR-7). None: not computed by the size enricher (SizeBytes comes from EstimatedSize or is unknown).</summary>
public enum SizeState
{
    None = 0,
    Calculating,
    Exact,
    AtLeast,
}

public enum InstallScope
{
    /// <summary>For all users (HKLM).</summary>
    Machine = 0,

    /// <summary>For the current user (HKCU).</summary>
    CurrentUser,
}

/// <summary>Flags computed by classifiers (F-017 FR-6…FR-12). Independent of each other.</summary>
[Flags]
public enum ProgramTraits
{
    None = 0,
    Is32Bit = 1,
    Hidden = 2,
    System = 4,

    /// <summary>S-15: leftover search is refused. System or SystemComponent = 1.</summary>
    NoLeftoverSearch = 8,
    Broken = 16,
    New = 32,
    Game = 64,
    Launcher = 128,
    AntiCheat = 256,
}

/// <summary>Result of the install-path check. Missing is equivalent to <see cref="ProgramTraits.Broken"/> for the built-in classifier.</summary>
public enum InstallPathState
{
    NoPaths = 0,
    Present,
    NotVerified,
    Missing,
}

public enum SourceState
{
    Loading = 0,
    Loaded,
    Failed,
    Partial,
}

/// <summary>F-067: what the game detector decided about a registry/MSI program. It never removes or changes anything; it only gives a trait.</summary>
public enum DetectedKind
{
    None = 0,
    Game,
    Launcher,
    AntiCheat,
}

/// <summary>What a record of a launcher provider is (F-068): the launcher itself, one of its games, or the hidden holder of its protected folders.</summary>
public enum LauncherRole
{
    None = 0,
    Launcher,
    Game,

    /// <summary>A record of the launcher that is not a game (an engine, a tool): linked to the launcher and removed like a game, without the Game trait (F-064 FR-2).</summary>
    Application,
    RootsHolder,
}

public static class InstallerTypeExtensions
{
    /// <summary>The program is a package: only its manager removes it, and its folder is never looked at while the manager has it.</summary>
    public static bool IsPackage(this InstallerType type) => type is InstallerType.Scoop or InstallerType.Chocolatey;
}
