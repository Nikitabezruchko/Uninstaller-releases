namespace Uninstaller.Core.Programs;

/// <summary>
/// The shared bag of program fields for every source, patch and merge (F-016/F-017). Adding a field = a property here plus one line
/// in <see cref="FillFrom"/>; a reflection test checks that <see cref="FillFrom"/> covers every property.
/// </summary>
public sealed record ProgramData
{
    public string? DisplayName { get; init; }

    public string? Publisher { get; init; }

    public string? Version { get; init; }

    public RegText? InstallLocation { get; init; }

    public RegText? InstallSource { get; init; }

    public RegText? DisplayIcon { get; init; }

    public RegText? UninstallString { get; init; }

    public RegText? QuietUninstallString { get; init; }

    public RegText? ModifyPath { get; init; }

    public string? UrlInfoAbout { get; init; }

    public string? HelpLink { get; init; }

    public string? UrlUpdateInfo { get; init; }

    public string? ParentKeyName { get; init; }

    public string? ParentDisplayName { get; init; }

    public string? ReleaseType { get; init; }

    public DateOnly? InstallDate { get; init; }

    /// <summary>True when <see cref="InstallDate"/> is the key's last write time (F-016 FR-9), not a value of the program.</summary>
    public bool InstallDateFromKeyTime { get; init; }

    public long? SizeBytes { get; init; }

    public bool SystemComponent { get; init; }

    public bool WindowsInstaller { get; init; }

    public bool NoRemove { get; init; }

    public bool NoModify { get; init; }

    public ProgramArchitecture Architecture { get; init; }

    public InstallScope Scope { get; init; }

    /// <summary>Name of the Uninstall subkey: the fallback display name and the KB check.</summary>
    public string? KeyName { get; init; }

    public string? ProductCode { get; init; }

    public string? PackageFamilyName { get; init; }

    public InstallerType InstallerType { get; init; }

    public MsiRegistration MsiState { get; init; }

    public string? PackageFullName { get; init; }

    public string? LogoPath { get; init; }

    public PackageHealth PackageState { get; init; }

    public SizeState SizeState { get; init; }

    /// <summary>F-068: set by a launcher provider; the id of the launcher (provider id).</summary>
    public string? LauncherId { get; init; }

    /// <summary>F-068: the id of the game in its launcher; null for the launcher itself.</summary>
    public string? LauncherGameId { get; init; }

    public LauncherRole LauncherRole { get; init; }

    /// <summary>F-067: set by the game detector (a patch); the trait comes from <c>DetectionClassifier</c>.</summary>
    public DetectedKind Detected { get; init; }

    /// <summary>This (primary) data; every missing field is taken from <paramref name="lowerPriority"/>. SystemComponent is OR-ed (S-15, FR-9); the other flags and the scope stay the primary's (F-017 FR-3).</summary>
    public ProgramData FillFrom(ProgramData lowerPriority)
    {
        ArgumentNullException.ThrowIfNull(lowerPriority);
        // A key-time date is only a fallback: a real InstallDate of the other record is more reliable (R1-1).
        var takeDate = InstallDate is null
            || (InstallDateFromKeyTime && !lowerPriority.InstallDateFromKeyTime && lowerPriority.InstallDate is not null);
        return this with
        {
            DisplayName = DisplayName ?? lowerPriority.DisplayName,
            Publisher = Publisher ?? lowerPriority.Publisher,
            Version = Version ?? lowerPriority.Version,
            InstallLocation = InstallLocation ?? lowerPriority.InstallLocation,
            InstallSource = InstallSource ?? lowerPriority.InstallSource,
            DisplayIcon = DisplayIcon ?? lowerPriority.DisplayIcon,
            UninstallString = UninstallString ?? lowerPriority.UninstallString,
            QuietUninstallString = QuietUninstallString ?? lowerPriority.QuietUninstallString,
            ModifyPath = ModifyPath ?? lowerPriority.ModifyPath,
            UrlInfoAbout = UrlInfoAbout ?? lowerPriority.UrlInfoAbout,
            HelpLink = HelpLink ?? lowerPriority.HelpLink,
            UrlUpdateInfo = UrlUpdateInfo ?? lowerPriority.UrlUpdateInfo,
            ParentKeyName = ParentKeyName ?? lowerPriority.ParentKeyName,
            ParentDisplayName = ParentDisplayName ?? lowerPriority.ParentDisplayName,
            ReleaseType = ReleaseType ?? lowerPriority.ReleaseType,
            InstallDate = takeDate ? lowerPriority.InstallDate : InstallDate,
            InstallDateFromKeyTime = takeDate ? lowerPriority.InstallDateFromKeyTime : InstallDateFromKeyTime,
            SizeBytes = SizeBytes ?? lowerPriority.SizeBytes,
            // S-15: one SystemComponent registration makes the whole program a system component (F-017 FR-9).
            SystemComponent = SystemComponent || lowerPriority.SystemComponent,
            Architecture = Architecture != ProgramArchitecture.Unknown ? Architecture : lowerPriority.Architecture,
            KeyName = KeyName ?? lowerPriority.KeyName,
            ProductCode = ProductCode ?? lowerPriority.ProductCode,
            PackageFamilyName = PackageFamilyName ?? lowerPriority.PackageFamilyName,
            InstallerType = InstallerType != InstallerType.Unknown ? InstallerType : lowerPriority.InstallerType,
            MsiState = MsiState != MsiRegistration.NotChecked ? MsiState : lowerPriority.MsiState,
            PackageFullName = PackageFullName ?? lowerPriority.PackageFullName,
            LogoPath = LogoPath ?? lowerPriority.LogoPath,
            PackageState = PackageState != PackageHealth.Ok ? PackageState : lowerPriority.PackageState,
            SizeState = SizeState != SizeState.None ? SizeState : lowerPriority.SizeState,
            LauncherId = LauncherId ?? lowerPriority.LauncherId,
            LauncherGameId = LauncherGameId ?? lowerPriority.LauncherGameId,
            LauncherRole = LauncherRole != LauncherRole.None ? LauncherRole : lowerPriority.LauncherRole,
            Detected = Detected != DetectedKind.None ? Detected : lowerPriority.Detected,
        };
    }
}
