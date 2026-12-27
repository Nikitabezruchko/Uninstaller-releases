namespace Uninstaller.Core.Abstractions;

public enum UnelevatedStartState
{
    /// <summary>The program was started in the context of the ordinary (not elevated) user. Nothing is waited for.</summary>
    Started,

    /// <summary>It is impossible to start it without elevation here (F-068 FR-8): it must NOT be started elevated instead.</summary>
    NeedsUnelevated,
    StartFailed,
}

public sealed record UnelevatedStartResult(UnelevatedStartState State, int? SystemError = null);

/// <summary>F-068 FR-8: starts a launcher/game executable WITHOUT elevation and does not wait for it. Fail-closed: when the
/// de-elevated start is not possible the answer is <see cref="UnelevatedStartState.NeedsUnelevated"/>, never an elevated start.</summary>
public interface IUnelevatedLauncher
{
    Task<UnelevatedStartResult> StartAsync(string executable, string arguments, CancellationToken ct);
}
