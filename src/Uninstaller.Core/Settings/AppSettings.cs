namespace Uninstaller.Core.Settings;

/// <summary>Color theme. JSON: "Dark" | "Light" | "System".</summary>
[DisplayEnum]
public enum AppTheme
{
    Dark,
    Light,
    System,
}

/// <summary>UI language. JSON: the two-letter code (<see cref="AppLanguages"/>).</summary>
[DisplayEnum]
public enum AppLanguage
{
    Ru,
    En,
    De,
    Es,
    Fr,
    Uk,
}

/// <summary>Two-letter codes of the UI languages, and the language for a Windows culture ("de-AT" is German; an unknown one is English).</summary>
public static class AppLanguages
{
    public static string Code(AppLanguage language) => language switch
    {
        AppLanguage.Ru => "ru",
        AppLanguage.De => "de",
        AppLanguage.Es => "es",
        AppLanguage.Fr => "fr",
        AppLanguage.Uk => "uk",
        _ => "en",
    };

    public static AppLanguage ForCulture(string cultureName)
    {
        ArgumentNullException.ThrowIfNull(cultureName);
        var code = cultureName.Split('-')[0];
        foreach (var language in Enum.GetValues<AppLanguage>())
        {
            if (Code(language).Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                return language;
            }
        }

        return AppLanguage.En;
    }
}

/// <summary>All application settings (F-004 FR-1): an immutable snapshot with the defaults of the spec.</summary>
public sealed record AppSettings
{
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;
    public const long MinPermanentDeleteThresholdBytes = 100L << 20;
    public const long MaxPermanentDeleteThresholdBytes = 100L << 30;
    public const long MinQuarantineLimitBytes = 1L << 30;
    public const long MaxQuarantineLimitBytes = 1L << 40;

    /// <summary>Folder name of the default quarantine in the root of the system volume.</summary>
    public const string DefaultQuarantineFolderName = "$UninstallerQuarantine";

    public AppTheme Theme { get; init; } = AppTheme.Dark;

    public AppLanguage Language { get; init; } = AppLanguage.En;

    public bool AutoRefresh { get; init; } = true;

    public bool ShowSystemComponents { get; init; }

    public bool SilentUninstall { get; init; }

    public bool CloseProcesses { get; init; } = true;

    public bool ShowLowConfidence { get; init; } = true;

    /// <summary>S-06: list what may belong to other programs as "Skipped". For information only: it can never be marked. Off by default.</summary>
    public bool ShowOtherPrograms { get; init; }

    /// <summary>F-078: the item in the Explorer context menu. Off by default.</summary>
    public bool ExplorerMenuEnabled { get; init; }

    /// <summary>F-081 FR-1: automatic update checks; the manual one works either way.</summary>
    public bool CheckUpdatesAutomatically { get; init; } = true;

    public DateTimeOffset? LastUpdateCheckUtc { get; init; }

    /// <summary>F-081 FR-3: "Skip this version".</summary>
    public string? SkippedUpdateVersion { get; init; }

    /// <summary>1..365.</summary>
    public int QuarantineRetentionDays { get; init; } = 30;

    /// <summary>P-77: off = the user's consent to permanent deletion: nothing is asked, and everything a removal puts into quarantine
    /// is erased once it has finished successfully (SAFETY S-12).</summary>
    public bool UseFileQuarantine { get; init; } = true;

    /// <summary>100 MiB .. 100 GiB.</summary>
    public long PermanentDeleteThresholdBytes { get; init; } = 1L << 30;

    /// <summary>1 GiB .. 1 TiB.</summary>
    public long QuarantineLimitBytes { get; init; } = 10L << 30;

    /// <summary>Quarantine folder of the system volume; default "&lt;SystemDrive&gt;\$UninstallerQuarantine".</summary>
    public required string QuarantineFolder { get; init; }

    /// <summary>Former quarantine folders; never shrinks (S-03, FR-10).</summary>
    public PathList PreviousQuarantineFolders { get; init; } = PathList.Empty;
}
