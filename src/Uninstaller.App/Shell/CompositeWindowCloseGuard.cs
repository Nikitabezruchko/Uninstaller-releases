namespace Uninstaller.App.Shell;

/// <summary>The window has one guard slot; this asks every guard that needs an answer, in order, and closes only if all agree.</summary>
public sealed class CompositeWindowCloseGuard(params IWindowCloseGuard[] guards) : IWindowCloseGuard
{
    public bool NeedsConfirmation => guards.Any(g => g.NeedsConfirmation);

    public async Task<bool> ConfirmCloseAsync()
    {
        foreach (var guard in guards.Where(g => g.NeedsConfirmation))
        {
            if (!await guard.ConfirmCloseAsync())
            {
                return false;
            }
        }

        return true;
    }
}
