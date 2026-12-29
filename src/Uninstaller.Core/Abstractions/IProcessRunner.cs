namespace Uninstaller.Core.Abstractions;

public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(string executable, string arguments,
        IProgress<UninstallerProgress>? waiting, CancellationToken ct);
}

/// <summary>Progress of waiting. <paramref name="HasWindow"/>: whether the started processes show a window; null when it is unknown.
/// <paramref name="ByHand"/>: nothing removes the program by itself, the user does it in the opened launcher (F-068 FR-8).</summary>
public readonly record struct UninstallerProgress(TimeSpan Elapsed, bool? HasWindow = null, bool ByHand = false);

public enum ProcessRunState { Completed, StartFailed, WaitStopped, WaitFailed }
/// <param name="ChildrenOutlivedRoot">F-057 FR-5: the started process ended while other processes of its job were still running - its
/// exit code does not tell how the uninstall ended.</param>
public sealed record ProcessRunResult(ProcessRunState State, int? ExitCode = null, int? SystemError = null, bool ChildrenOutlivedRoot = false);
