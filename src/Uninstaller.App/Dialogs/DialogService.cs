using Microsoft.Extensions.Logging;
using Uninstaller.App.Services;

namespace Uninstaller.App.Dialogs;

/// <summary>
/// Queue of dialogs: one is shown at a time, the rest wait in order. Only <see cref="ShowAsync{TResult}"/>, the token and
/// <see cref="CancelAll"/> are called from any thread; the host is touched on the UI thread only. The answer reaches the caller
/// from the dialog's completion source at once, without waiting for the host or an animation (FR-14).
/// </summary>
public sealed class DialogService(IDialogHost host, IUiDispatcher ui, ILogger<DialogService> log) : IDialogService
{
    private readonly Lock _gate = new();
    private readonly List<Entry> _queue = [];
    private Entry? _active;
    private bool _pumpPosted;

    public bool IsShowing
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count > 0 || _active is { Dialog.IsCompleted: false };
            }
        }
    }

    public async Task<TResult?> ShowAsync<TResult>(DialogViewModel<TResult> dialog, CancellationToken cancellationToken = default)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (cancellationToken.IsCancellationRequested)
        {
            dialog.Cancel();
            return null;
        }

        var entry = new Entry(dialog);
        var postPump = false;
        lock (_gate)
        {
            _queue.Add(entry);
            if (_active is null && !_pumpPosted)
            {
                _pumpPosted = true;
                postPump = true;
            }
        }

        if (postPump)
        {
            ui.Post(Pump);
        }

        await using (cancellationToken.Register(() => OnTokenCancelled(entry)).ConfigureAwait(false))
        {
            return await dialog.Result.ConfigureAwait(false);
        }
    }

    public void CancelAll()
    {
        List<Entry> all;
        lock (_gate)
        {
            all = [.. _queue];
            _queue.Clear();
            if (_active is not null)
            {
                all.Add(_active);
            }
        }

        foreach (var entry in all)
        {
            entry.Dialog.Cancel();
        }
    }

    private void OnTokenCancelled(Entry entry)
    {
        lock (_gate)
        {
            _queue.Remove(entry); // not shown yet: it will never be shown
        }

        entry.Dialog.Cancel();
    }

    // UI thread.
    private void Pump()
    {
        while (true)
        {
            Entry next;
            lock (_gate)
            {
                _pumpPosted = false;
                if (_active is not null || _queue.Count == 0)
                {
                    return;
                }

                next = _queue[0];
                _queue.RemoveAt(0);
                if (next.Dialog.IsCompleted)
                {
                    continue;
                }

                _active = next;
            }

            next.Dialog.Completed += () => ui.Post(() => OnCompleted(next));
            try
            {
                host.Present(next.Dialog);
                next.Dialog.OnShown();
            }
            catch (Exception e)
            {
                log.LogError(e, "A dialog could not be shown; it is cancelled.");
                next.Dialog.Cancel();
            }

            if (next.Dialog.IsCompleted)
            {
                ui.Post(() => OnCompleted(next)); // completed before the subscription (or failed to show); OnCompleted runs once
            }

            return;
        }
    }

    // UI thread.
    private void OnCompleted(Entry entry)
    {
        if (!entry.TryMarkHandled())
        {
            return;
        }

        try
        {
            host.Clear(entry.Dialog);
        }
        catch (Exception e)
        {
            log.LogError(e, "A dialog could not be removed from the host.");
        }

        lock (_gate)
        {
            if (ReferenceEquals(_active, entry))
            {
                _active = null;
            }
        }

        Pump();
    }

    private sealed class Entry(DialogViewModel dialog)
    {
        public DialogViewModel Dialog { get; } = dialog;

        private int _handled;

        public bool TryMarkHandled() => Interlocked.Exchange(ref _handled, 1) == 0;
    }
}
