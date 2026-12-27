namespace Uninstaller.Core.Abstractions;

/// <summary>Synchronous environment primitives (ADR-002): variables, known folders, volumes, process user.</summary>
public interface ISystemEnvironment
{
    /// <summary>SID of the process user, "S-1-5-21-...".</summary>
    string CurrentUserSid { get; }

    /// <summary>Windows UI language of the process user, e.g. "ru-RU"; not affected by CultureInfo changes in the process.</summary>
    /// <exception cref="SystemIoException">Other — cannot tell.</exception>
    string UiCultureName { get; }

    /// <summary>
    /// One pass, like ExpandEnvironmentStrings: defined variables (case-insensitive) are replaced, undefined ones stay
    /// literally "%NAME%" so S-19 can detect them (FR-15). A variable defined as "" expands to "".
    /// </summary>
    string ExpandEnvironmentVariables(string value);

    /// <summary>Absolute path without trailing '\' (except SystemDrive), or null if the folder cannot be determined (FR-16).</summary>
    string? GetKnownFolder(KnownFolder folder);

    /// <summary>True only for a drive root with no other active letter for the same device.</summary>
    bool IsUniqueVolumeLetter(string driveRoot);

    IReadOnlyList<VolumeInfo> GetVolumes();

    /// <summary>
    /// Volume containing path (longest root prefix on a segment boundary; Platform: GetVolumePathName, mount points
    /// included), or null if none.
    /// </summary>
    VolumeInfo? GetVolumeForPath(string path);

    /// <summary>For a drive root "X:\": the folder this drive letter is an alias of (subst / DefineDosDevice to "\??\..."),
    /// as an absolute path without trailing '\' (e.g. "C:\Windows"); null if the letter is a real volume, a network drive or
    /// not defined. Platform: QueryDosDevice.</summary>
    /// <exception cref="ArgumentException">driveRoot is not of the form "X:\".</exception>
    /// <exception cref="SystemIoException">Other — cannot tell (never null for "don't know").</exception>
    string? GetDriveAliasTarget(string driveRoot);
}
