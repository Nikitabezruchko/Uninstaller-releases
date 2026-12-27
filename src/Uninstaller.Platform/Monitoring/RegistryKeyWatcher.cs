using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Monitoring;

/// <summary>
/// Watches one registry key (and its subtree) with RegNotifyChangeKeyValue — notifications, no polling (ADR-006). If the key does not
/// exist, the nearest existing ancestor is watched (names only) until the key appears; the key is never created (F-026 FR-2).
/// After every signal the key is opened again BEFORE the change is reported, so what the consumer reads is not older than the signal and
/// a deleted key (which signals at once on its old handle) cannot loop. Read-only: KEY_NOTIFY access only.
/// </summary>
internal sealed class RegistryKeyWatcher : IDisposable
{
    private const uint SubtreeFilter = Native.RegNotifyChangeName | Native.RegNotifyChangeLastSet | Native.RegNotifyThreadAgnostic;
    private const uint AncestorFilter = Native.RegNotifyChangeName | Native.RegNotifyThreadAgnostic;

    private readonly SafeRegistryHandle _root;
    private readonly bool _ownsRoot;
    private readonly string[] _segments;
    private readonly string _display;
    private readonly Action _onChanged;
    private readonly Action<Exception> _onBroken;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _event = new(false); // one registered wait for the life of the watcher; each signal runs the callback once
    private SafeRegistryHandle? _key;
    private RegisteredWaitHandle? _wait;
    private bool _watchingTarget;
    private bool _disposed;

    /// <param name="root">Opened root (HKLM or HKU\SID); <paramref name="ownsRoot"/> — closed on Dispose.</param>
    /// <param name="physicalSubKey">Physical path under the root, e.g. "SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall".</param>
    /// <exception cref="SystemIoException">The first subscription could not be created.</exception>
    public RegistryKeyWatcher(SafeRegistryHandle root, bool ownsRoot, string physicalSubKey, string display, Action onChanged, Action<Exception> onBroken)
    {
        _root = root;
        _ownsRoot = ownsRoot;
        _segments = physicalSubKey.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        _display = display;
        _onChanged = onChanged;
        _onBroken = onBroken;
        try
        {
            lock (_gate)
            {
                _wait = ThreadPool.RegisterWaitForSingleObject(_event, OnSignaled, null, Timeout.Infinite, executeOnlyOnce: false);
                Arm();
            }
        }
        catch
        {
            Dispose();
            throw;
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
            _wait?.Unregister(null); // does not wait for a running callback; it sees _disposed and leaves
            _wait = null;
            _key?.Dispose();
            _key = null;
            if (_ownsRoot)
            {
                _root.Dispose();
            }

            _event.Dispose();
        }
    }

    // Opens the target (or the nearest existing ancestor) and subscribes. Under the lock. Throws SystemIoException.
    private void Arm()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (key, target) = OpenNearest();
            _key?.Dispose();
            _key = key;
            _watchingTarget = target;
            _event.Reset();
            var error = Advapi32.RegNotifyChangeKeyValue(key, target, target ? SubtreeFilter : AncestorFilter, _event.SafeWaitHandle, true);
            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, _display);
            }

            if (target || attempt == 2 || !TargetExistsNow())
            {
                return;
            }

            // The key appeared between "not found" and the subscription on the ancestor: switch to it now.
        }
    }

    private (SafeRegistryHandle Key, bool IsTarget) OpenNearest()
    {
        for (var depth = _segments.Length; depth >= 0; depth--)
        {
            var path = string.Join('\\', _segments.Take(depth));
            var error = Advapi32.RegOpenKeyEx(_root, depth == 0 ? null : path, 0, Native.KeyNotify | Native.KeyWow64_64Key, out var handle);
            if (error == Win32Error.Success)
            {
                return (handle, depth == _segments.Length);
            }

            handle.Dispose();
            if (error != Win32Error.FileNotFound && error != Win32Error.PathNotFound)
            {
                throw NativeErrorMapper.Win32Exception(error, _display);
            }
        }

        throw new SystemIoException(IoErrorKind.NotFound, _display, "The registry root cannot be opened.");
    }

    private bool TargetExistsNow()
    {
        var error = Advapi32.RegOpenKeyEx(_root, string.Join('\\', _segments), 0, Native.KeyNotify | Native.KeyWow64_64Key, out var handle);
        handle.Dispose();
        return error == Win32Error.Success;
    }

    private void OnSignaled(object? state, bool timedOut)
    {
        var report = false;
        Exception? broken = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var wasTarget = _watchingTarget;
            try
            {
                Arm();
                // A signal on an ancestor that did not lead to the key is not news.
                report = wasTarget || _watchingTarget;
            }
            catch (Exception e)
            {
                broken = e;
            }
        }

        try
        {
            if (broken is not null)
            {
                _onBroken(broken);
            }
            else if (report)
            {
                _onChanged();
            }
        }
        catch
        {
            // a consumer's failure must not kill the pool thread
        }
    }
}
