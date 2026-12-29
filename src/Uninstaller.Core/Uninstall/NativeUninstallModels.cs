using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

public enum NativeOutcome
{
    Removed, RemovedRebootRequired, Unconfirmed, PendingReboot, UserCancelled, Error,
    NotFound, AlreadyRemoved, StartFailed, WaitStopped, Busy
}
public enum NativeReason
{
    UnsupportedSource, MissingCommand, UnexpandedPath, InvalidFormat, RelativePath,
    UnsupportedType, MissingFile, UnknownRegistration, JournalUnavailable, SystemError, WaitFailed, VerificationFailed,
    PackageChanged, PackageProtected, PackageUnavailable, PackageStateUnknown,
    LauncherNotFound, NoLauncherMethod, InvalidGameId, UnelevatedRequired,

    /// <summary>The check could not answer (a read error): nothing is known about the uninstaller.</summary>
    CheckError,

    /// <summary>The Uninstall entry is there, but Windows Installer knows no such product.</summary>
    ProductNotRegistered,

    // F-091: a package manager. None of these proves that there is no uninstaller, and none offers a removal without it.
    PackageToolNotFound,

    /// <summary>Someone besides administrators can change what the manager would run elevated.</summary>
    PackageToolUnsafe,
    PackageForAllUsers,
    PackageToolNotStarted,
}
public sealed record NativeResult(Guid OperationId, InstalledProgram Program, NativeOutcome Outcome,
    TimeSpan Elapsed, bool? EntryGone = null, int? ExitCode = null,
    NativeReason? Reason = null, int? SystemError = null)
{
    /// <summary>F-057 FR-5: the program's own uninstaller that was run; set only by the registry method, null when nothing of the
    /// program was started (a command of a launcher or of a package manager, a Store removal).</summary>
    public string? Executable { get; init; }

    /// <summary>F-057 FR-5: <see cref="Executable"/> as a path; null - it cannot stand for the program (it lies in the Windows folder
    /// or cannot be normalized).</summary>
    public Paths.NormalizedPath? ExecutablePath { get; init; }

    /// <summary>F-057 FR-5: the run was the system msiexec for the product of the program.</summary>
    public bool IsMsiexec { get; init; }

    /// <summary>F-057 FR-5: processes of the uninstaller were still running when its main process ended.</summary>
    public bool ChildrenOutlivedRoot { get; init; }
}
