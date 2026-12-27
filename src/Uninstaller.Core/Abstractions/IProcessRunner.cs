namespace Uninstaller.Core.Abstractions;

public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(string executable, string arguments,
        IProgress<UninstallerProgress>? waiting, CancellationToken ct);
}
/// <summary>Progress of waiting. <paramref name="HasWindow"/>: whether the started processes show a window; null when it is unknown.</summary>
public readonly record struct UninstallerProgress(TimeSpan Elapsed, bool? HasWindow = null);
public enum ProcessRunState { Completed, StartFailed, WaitStopped, WaitFailed }
public sealed record ProcessRunResult(ProcessRunState State, int? ExitCode = null, int? SystemError = null);
