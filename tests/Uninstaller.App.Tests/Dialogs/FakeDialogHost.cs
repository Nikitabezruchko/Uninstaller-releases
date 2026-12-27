using Uninstaller.App.Dialogs;

namespace Uninstaller.App.Tests.Dialogs;

/// <summary>A host stub for the dialog service: records what is shown, on which thread, and how many at once (AC-1, AC-3, AC-4).</summary>
internal sealed class FakeDialogHost : IDialogHost
{
    private readonly List<DialogViewModel> _presented = [];
    private int _open;

    public DialogViewModel? Current { get; private set; }

    public IReadOnlyList<DialogViewModel> Presented => _presented;

    public int MaxConcurrent { get; private set; }

    public int? PresentThreadId { get; private set; }

    public void Present(DialogViewModel dialog)
    {
        PresentThreadId = Environment.CurrentManagedThreadId;
        _presented.Add(dialog);
        Current = dialog;
        MaxConcurrent = Math.Max(MaxConcurrent, ++_open);
    }

    public void Clear(DialogViewModel dialog)
    {
        if (ReferenceEquals(Current, dialog))
        {
            Current = null;
            _open--;
        }
    }
}
