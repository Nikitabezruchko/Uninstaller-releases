namespace Uninstaller.Core.Abstractions;

/// <summary>What is watched (ADR-006, ADR-013): the four views of the Uninstall key and the Store packages of the current user.</summary>
public enum WatchTarget
{
    UninstallMachine64,
    UninstallMachine32,
    UninstallUser64,
    UninstallUser32,
    StorePackages,
}

/// <summary>Notifications about system changes that make the program list stale. Read-only: it only subscribes (ADR-013).</summary>
public interface ISystemChangeMonitor
{
    /// <summary>
    /// <paramref name="onChanged"/> runs on a pool thread, must not block, and may be called before this method returns.
    /// <paramref name="onBroken"/>: the subscription is dead (dispose the handle anyway).
    /// </summary>
    /// <exception cref="SystemIoException">The subscription could not be created.</exception>
    IDisposable Subscribe(WatchTarget target, Action onChanged, Action<Exception> onBroken);
}
