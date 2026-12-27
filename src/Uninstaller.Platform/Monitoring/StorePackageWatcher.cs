using Uninstaller.Core.Abstractions;
using Windows.ApplicationModel;

namespace Uninstaller.Platform.Monitoring;

/// <summary>
/// Store packages of the current user (PackageCatalog events). Installing/uninstalling/updating count only when COMPLETE (a started
/// operation is not a change yet); a status change always counts. Read-only: it subscribes and nothing else.
/// </summary>
internal sealed class StorePackageWatcher : IDisposable
{
    private readonly PackageCatalog _catalog;
    private readonly Action _onChanged;
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <exception cref="SystemIoException">The package service is not available.</exception>
    public StorePackageWatcher(Action onChanged)
    {
        _onChanged = onChanged;
        try
        {
            _catalog = PackageCatalog.OpenForCurrentUser();
            _catalog.PackageInstalling += OnInstalling;
            _catalog.PackageUninstalling += OnUninstalling;
            _catalog.PackageUpdating += OnUpdating;
            _catalog.PackageStatusChanged += OnStatusChanged;
        }
        catch (Exception e)
        {
            throw new SystemIoException(IoErrorKind.Other, "PackageCatalog", "The package catalog cannot be watched.", innerException: e);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _catalog.PackageInstalling -= OnInstalling;
        _catalog.PackageUninstalling -= OnUninstalling;
        _catalog.PackageUpdating -= OnUpdating;
        _catalog.PackageStatusChanged -= OnStatusChanged;
    }

    private void OnInstalling(PackageCatalog sender, PackageInstallingEventArgs e)
    {
        if (e.IsComplete)
        {
            Raise();
        }
    }

    private void OnUninstalling(PackageCatalog sender, PackageUninstallingEventArgs e)
    {
        if (e.IsComplete)
        {
            Raise();
        }
    }

    private void OnUpdating(PackageCatalog sender, PackageUpdatingEventArgs e)
    {
        if (e.IsComplete)
        {
            Raise();
        }
    }

    private void OnStatusChanged(PackageCatalog sender, PackageStatusChangedEventArgs e) => Raise();

    private void Raise()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            _onChanged();
        }
        catch
        {
            // a consumer's failure must not reach the WinRT event source
        }
    }
}
