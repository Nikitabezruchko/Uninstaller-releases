using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Controllable <see cref="IProcessRunner"/> (S-17: nothing is started). <see cref="OnRun"/> is "what the uninstaller did" (it may
/// change a <see cref="FakeSystem"/>) and returns the exit code. With <see cref="Hold"/> the process "runs" until the wait is
/// cancelled: the runner then reports WaitStopped and the process stays <see cref="Alive"/> — like the real runner, it never kills.
/// </summary>
public sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Lock _gate = new();
    private readonly List<(string Executable, string Arguments)> _calls = [];
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _alive;

    /// <summary>The simulated uninstaller: gets the executable and the arguments, returns the exit code.</summary>
    public Func<string, string, int> OnRun { get; set; } = (_, _) => 0;

    /// <summary>The process never exits by itself; only cancelling the wait returns (WaitStopped).</summary>
    public bool Hold { get; set; }

    /// <summary>Nothing is started: StartFailed.</summary>
    public bool FailStart { get; set; }

    /// <summary>The Win32 error of a failed start; "access denied" is a refusal of F-057 FR-5.</summary>
    public int StartError { get; set; } = 5;

    /// <summary>The main process ended while others of its job were still running (F-057 FR-5).</summary>
    public bool ChildrenOutlivedRoot { get; set; }

    public IReadOnlyList<(string Executable, string Arguments)> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Processes that were started and never ended (a stopped wait leaves its process running).</summary>
    public int Alive => Volatile.Read(ref _alive);

    /// <summary>Completes once a held process is being waited for.</summary>
    public Task Waiting => _waiting.Task;

    public async Task<ProcessRunResult> RunAsync(string executable, string arguments, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        lock (_gate)
        {
            _calls.Add((executable, arguments));
        }

        if (FailStart)
        {
            return new ProcessRunResult(ProcessRunState.StartFailed, SystemError: StartError);
        }

        if (!Hold)
        {
            return new ProcessRunResult(ProcessRunState.Completed, OnRun(executable, arguments), ChildrenOutlivedRoot: ChildrenOutlivedRoot);
        }

        Interlocked.Increment(ref _alive);
        waiting?.Report(new(TimeSpan.FromSeconds(1)));
        _waiting.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        return new ProcessRunResult(ProcessRunState.WaitStopped);
    }
}
