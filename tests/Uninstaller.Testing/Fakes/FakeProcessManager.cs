using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

public sealed class FakeProcessManager : IProcessManager
{
    public ProcessSnapshot Snapshot { get; set; } = new(1, 1, "user", []);
    public int Reads { get; private set; }
    public List<ProcessInstance> Requests { get; } = [];
    public Func<ProcessInstance, TimeSpan, CancellationToken, CloseResult> OnRequest { get; set; } = (_, _, _) => CloseResult.Closed;

    public Task<ProcessSnapshot> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads++;
        return Task.FromResult(Snapshot);
    }

    /// <summary>Files of processes of other sessions; the ones of <see cref="Snapshot"/> are added.</summary>
    public List<string> OtherSessions { get; } = [];

    public List<string> UnreadableNames { get; } = [];

    public Task<ProcessPaths> ListPathsAsync(CancellationToken ct) =>
        Task.FromResult(new ProcessPaths([.. Snapshot.Processes.Select(p => p.Path), .. OtherSessions], [.. UnreadableNames]));

    /// <summary>Instances that are provably gone (BUG-047-01).</summary>
    public HashSet<ProcessInstance> Exited { get; } = [];

    /// <summary>Instances that end only when the caller is willing to wait.</summary>
    public HashSet<ProcessInstance> EndsWhenWaitedFor { get; } = [];

    public Action? BeforeExitCheck { get; set; }

    public Task<bool> HasExitedAsync(ProcessInstance expected, TimeSpan wait, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeExitCheck?.Invoke();
        BeforeExitCheck = null;
        if (wait > TimeSpan.Zero && EndsWhenWaitedFor.Contains(expected))
        {
            Exited.Add(expected);
        }

        return Task.FromResult(Exited.Contains(expected));
    }

    public List<ProcessInstance> Terminations { get; } = [];
    public Func<ProcessInstance, TimeSpan, CancellationToken, CloseResult> OnTerminate { get; set; } = (_, _, _) => CloseResult.Closed;

    public Task<CloseResult> TerminateAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Snapshot.Processes.Contains(expected) || expected.Pid == Snapshot.CurrentPid
            || expected.Session != Snapshot.Session || expected.Sid != Snapshot.Sid)
        {
            return Task.FromResult(CloseResult.Changed);
        }

        Terminations.Add(expected);
        var result = OnTerminate(expected, timeout, ct);
        if (result == CloseResult.Closed)
        {
            Exited.Add(expected);
        }

        return Task.FromResult(result);
    }

    public Task<CloseResult> CloseAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Snapshot.Processes.Contains(expected) || expected.Pid == Snapshot.CurrentPid
            || expected.Session != Snapshot.Session || expected.Sid != Snapshot.Sid)
        {
            return Task.FromResult(CloseResult.Changed);
        }

        if (Exited.Contains(expected))
        {
            return Task.FromResult(CloseResult.Unavailable); // as the platform: there is no such process any more
        }

        Requests.Add(expected);
        return Task.FromResult(OnRequest(expected, timeout, ct));
    }
}
