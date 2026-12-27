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
    NativeReason? Reason = null, int? SystemError = null);
