namespace Uninstaller.App.Shell;

/// <summary>F-078 FR-6: whether a removal scenario (one program or a batch) is active.</summary>
public sealed class RemovalActivity(Func<bool> uninstall, Func<bool> batch)
{
    public bool IsBusy => uninstall() || batch();
}
