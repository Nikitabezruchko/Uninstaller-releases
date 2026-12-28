using System.Collections.Immutable;

namespace Uninstaller.Core.Abstractions;

public sealed record ProcessInstance(int Pid, long StartTimeUtcTicks, int Session, string Sid, string Path);

public sealed record ProcessSnapshot(int CurrentPid, int Session, string Sid, ImmutableArray<ProcessInstance> Processes,
    int Inaccessible = 0);

/// <summary>Files of every running process of every session. <paramref name="Unreadable"/>: names without ".exe" of those whose file cannot be told.</summary>
public sealed record ProcessPaths(ImmutableArray<string> Paths, ImmutableArray<string> Unreadable);

public enum CloseResult
{
    Changed,
    Unavailable,
    Refused,
    TimedOut,
    Closed,
}

public interface IProcessManager
{
    Task<ProcessSnapshot> ListAsync(CancellationToken ct);

    /// <summary>All sessions, the own process and services included. Read-only; never a basis for closing anything.</summary>
    Task<ProcessPaths> ListPathsAsync(CancellationToken ct);

    /// <summary>True only on proof that this instance has ended: its PID names no process, the process has exited, or the PID now
    /// belongs to another instance (another start time). Waits up to <paramref name="wait"/>. "Cannot tell" is false. Read-only.</summary>
    Task<bool> HasExitedAsync(ProcessInstance expected, TimeSpan wait, CancellationToken ct);

    /// <summary>Revalidate every field on the live instance and request ordinary window closure only.</summary>
    Task<CloseResult> CloseAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct);

    /// <summary>F-047 FR-5, only on an explicit choice of the user: revalidate every field on the opened process and end THAT handle -
    /// never its children. <see cref="CloseResult.Closed"/> — it has ended.</summary>
    Task<CloseResult> TerminateAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct);
}
