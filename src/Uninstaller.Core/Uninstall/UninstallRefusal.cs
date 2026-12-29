using Uninstaller.Core.Anchors;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-057 FR-5, FR-6 (S-11, P-109): when the program's own uninstaller counts as having refused, and for whom the application then
/// removes the install folder itself. Pure. The lists are closed: everything that is not named here keeps the question of F-054 FR-7.
/// </summary>
public static class UninstallRefusal
{
    /// <summary>The file did not open or the start is forbidden (never 1223: the user said "no" to UAC).</summary>
    private static readonly HashSet<int> StartErrors = [2, 3, 5, 193, 216, 225, 1260, 4551, 14001];

    /// <summary>Never a refusal: the user cancelled, the process was closed, a restart or another installation is in the way.</summary>
    private static readonly HashSet<int> NeverRefusal =
    [
        -1, 1, 2, 21, 29, 60, 1223, 1602, 1604, 1618, 3010, 1641,
        unchecked((int)0x800704C7), unchecked((int)0x80070642), unchecked((int)0xC000013A),
    ];

    /// <summary>1603 is not here: msiexec returns it also when the user declines a dialog of the package.</summary>
    private static readonly HashSet<int> MsiRefusals = [1605, 1612, 1619, 1620];

    /// <summary>Real crashes only: Windows ends a hung window closed by the user with 0xCFFFFFFF and a start cut short by a
    /// logoff with 0xC000026B.</summary>
    private static readonly HashSet<uint> Crashes = [0xC0000005, 0xC0000409, 0xC0000374, 0xC00000FD, 0xC0000135, 0xC0000139, 0xC000007B];

    private const int ChromiumRefusal = 93;

    /// <summary>FR-6: a program of the registry with an uninstaller of its own, and none of the excluded kinds.</summary>
    public static bool Covers(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        const ProgramTraits excluded = ProgramTraits.System | ProgramTraits.NoLeftoverSearch | ProgramTraits.Launcher | ProgramTraits.AntiCheat;
        var data = program.Data;
        return (program.Traits & excluded) == 0 && !data.SystemComponent && !program.IsLauncher
            && data.LauncherRole != LauncherRole.RootsHolder && !InstallerIdentity.IsOwn(program)
            && data.InstallerType != InstallerType.Store && !data.InstallerType.IsPackage()
            && !program.LinkedKeys.IsDefaultOrEmpty
            // A game of a launcher counts only through an Uninstall entry of its own, and never when that entry only calls the launcher.
            && (program.SourceId == RegistryProgramSource.SourceId || LauncherUninstallMethod.Project(program) is not null)
            && !(data.UninstallString is { } command && AnchorExtractor.IsUriDelegation(command.Value));
    }

    /// <summary>FR-5. <see cref="NativeResult.Executable"/> is set only when the program's own uninstaller was run.</summary>
    public static bool IsRefusal(NativeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Executable is not { } executable)
        {
            return false;
        }

        if (result.Outcome == NativeOutcome.StartFailed)
        {
            return result.Reason == NativeReason.SystemError && result.SystemError is { } error && StartErrors.Contains(error);
        }

        if (result is not { Outcome: NativeOutcome.Error, Reason: null, ExitCode: { } code, EntryGone: false } || NeverRefusal.Contains(code))
        {
            return false;
        }

        return (result.Program.Data.InstallerType == InstallerType.Msi && MsiRefusals.Contains(code))
            || (code == ChromiumRefusal && ChromiumFolder(executable) is not null)
            || (!result.ChildrenOutlivedRoot && Crashes.Contains(unchecked((uint)code)));
    }

    /// <summary>FR-12: the folder of a Chromium program whose uninstaller is "&lt;folder&gt;\&lt;version&gt;\Installer\setup.exe"; else null.</summary>
    internal static string? ChromiumFolder(string executable)
    {
        var parts = executable.Split('\\');
        if (parts.Length < 4 || !parts[^1].Equals("setup.exe", StringComparison.OrdinalIgnoreCase)
            || !parts[^2].Equals("Installer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var version = parts[^3].Split('.');
        return version.Length > 1 && version.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)) ? string.Join('\\', parts[..^3]) : null;
    }
}
