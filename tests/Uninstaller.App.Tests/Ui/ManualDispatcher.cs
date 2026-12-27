using Uninstaller.App.Services;

namespace Uninstaller.App.Tests.Ui;

/// <summary>
/// A test "UI thread": Post queues, <see cref="RunAll"/> runs the queue on the thread that calls it and makes it the "UI thread".
/// </summary>
internal sealed class ManualDispatcher : IUiDispatcher
{
    private readonly Queue<Action> _queue = new();
    private int _uiThreadId = Environment.CurrentManagedThreadId;

    /// <summary>The thread that last ran the queue — the "UI thread" of the moment.</summary>
    public int UiThreadId => _uiThreadId;

    public int PendingCount
    {
        get
        {
            lock (_queue)
            {
                return _queue.Count;
            }
        }
    }

    public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThreadId;

    public void Post(Action action)
    {
        lock (_queue)
        {
            _queue.Enqueue(action);
        }
    }

    /// <summary>Runs queued actions, including those they post, until the queue is empty.</summary>
    public void RunAll()
    {
        _uiThreadId = Environment.CurrentManagedThreadId;
        while (true)
        {
            Action next;
            lock (_queue)
            {
                if (_queue.Count == 0)
                {
                    return;
                }

                next = _queue.Dequeue();
            }

            next();
        }
    }
}

/// <summary>Runs posted actions at once, on the caller's thread.</summary>
internal sealed class ImmediateDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;

    public void Post(Action action) => action();
}
