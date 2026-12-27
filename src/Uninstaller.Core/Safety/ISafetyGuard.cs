using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Safety;

/// <summary>
/// The checks of <see cref="SafetyGuard"/> as consumers see them (F-028 pipeline, F-049 removal). <see cref="SafetyGuard"/> is the
/// only implementation; the interface exists so a consumer can be tested with a substitute (F-028 AC-7). Fail-closed contract:
/// any failure is a rejection, never an exception for a target.
/// </summary>
public interface ISafetyGuard
{
    SafetyVerdict Evaluate(FindingTarget target, SafetyContext context);

    /// <summary>A path as the system gives it: normalized here (an S-19 refusal is a verdict, not an exception), then as <see cref="Evaluate"/>.</summary>
    SafetyVerdict EvaluatePath(string path, PathInputKind inputKind, bool isDirectory, SafetyContext context);

    SafetyVerdict Recheck(FindingTarget target, SafetyContext context);

    /// <summary>
    /// S-09 alone, whatever the other rules say of the file: does another program count on it? For what USES a file (a service, a task,
    /// a firewall rule) and stays with it. Null = no; a file that cannot be judged is a refusal. <paramref name="isRecheck"/>: read afresh (S-14).
    /// </summary>
    SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck);

    /// <summary>
    /// F-082 FR-8: every rule as in <see cref="Evaluate"/>, except that S-05 does not object to roots of
    /// OTHER programs strictly inside the folder ("inside a foreign root" still rejects). Only for folders whose Evaluate was rejected
    /// with S05/ContainsOtherProgramRoot; such a folder is never removed as a whole (S-10). A file target is evaluated as usual.
    /// </summary>
    SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context);

    /// <summary>
    /// F-008 FR-23: may the folder be the quarantine folder of the system volume (S-19, S-03, S-13). Used by the settings window
    /// (F-062) and by the quarantine store (F-038 FR-2, FR-13) for the current and previous folders. Text input; reads afresh.
    /// An allowed verdict carries the normalized folder as its <see cref="FileSystemTarget"/>.
    /// </summary>
    SafetyVerdict ValidateQuarantineFolder(string candidate);
}
