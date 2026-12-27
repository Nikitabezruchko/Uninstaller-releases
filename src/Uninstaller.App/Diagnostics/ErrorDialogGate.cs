namespace Uninstaller.App.Diagnostics;

/// <summary>
/// F-086 FR-13: at most one error dialog at a time; more than 5 errors within 10 s switch dialogs off for 60 s
/// (the errors are still logged by the reporter).
/// </summary>
public sealed class ErrorDialogGate(TimeProvider time)
{
    private const int MaxInWindow = 5;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private readonly Queue<DateTimeOffset> _recent = new();
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private bool _open;

    /// <summary>True — show the dialog now; then <see cref="Exit"/> must follow when it is closed.</summary>
    public bool TryEnter()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            _recent.Enqueue(now);
            while (_recent.Count > 0 && now - _recent.Peek() > Window)
            {
                _recent.Dequeue();
            }

            if (_recent.Count > MaxInWindow)
            {
                _pausedUntil = now + Pause;
                _recent.Clear();
            }

            if (_open || now < _pausedUntil)
            {
                return false;
            }

            _open = true;
            return true;
        }
    }

    public void Exit()
    {
        lock (_gate)
        {
            _open = false;
        }
    }
}
