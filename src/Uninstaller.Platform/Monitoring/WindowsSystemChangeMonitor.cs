using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Monitoring;

/// <summary>
/// <see cref="ISystemChangeMonitor"/> on notifications (F-026 FR-1, ADR-006/ADR-013): the four views of the Uninstall key and the Store
/// packages. Views that are the same physical key share one watcher (HKCU 64/32). Only subscribes; changes nothing.
/// </summary>
internal sealed class WindowsSystemChangeMonitor(ISystemEnvironment environment) : ISystemChangeMonitor
{
    private const string MachineUninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UserUninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Shared> _shared = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Shared
    {
        public required RegistryKeyWatcher Watcher { get; init; }

        public List<(Action Changed, Action<Exception> Broken)> Consumers { get; } = [];
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                dispose();
            }
        }
    }

    public IDisposable Subscribe(WatchTarget target, Action onChanged, Action<Exception> onBroken)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        ArgumentNullException.ThrowIfNull(onBroken);
        if (!Enum.IsDefined(target))
        {
            throw new ArgumentOutOfRangeException(nameof(target), target, "Undefined watch target.");
        }

        if (target == WatchTarget.StorePackages)
        {
            var store = new StorePackageWatcher(onChanged);
            return new Subscription(store.Dispose);
        }

        var (hive, view) = target switch
        {
            WatchTarget.UninstallMachine64 => (RegistryHive.LocalMachine, RegistryView.Registry64),
            WatchTarget.UninstallMachine32 => (RegistryHive.LocalMachine, RegistryView.Registry32),
            WatchTarget.UninstallUser64 => (RegistryHive.CurrentUser, RegistryView.Registry64),
            _ => (RegistryHive.CurrentUser, RegistryView.Registry32),
        };
        var physical = RegistryViewMapping.ToPhysical(hive, view, hive == RegistryHive.LocalMachine ? MachineUninstall : UserUninstall);
        var key = hive + "|" + physical;
        var consumer = (onChanged, onBroken);
        lock (_gate)
        {
            if (!_shared.TryGetValue(key, out var shared))
            {
                shared = CreateShared(hive, physical);
                _shared[key] = shared;
            }

            shared.Consumers.Add(consumer);
            return new Subscription(() => Release(key, consumer));
        }
    }

    private Shared CreateShared(RegistryHive hive, string physical)
    {
        var display = (hive == RegistryHive.LocalMachine ? "HKLM\\" : "HKCU\\") + physical;
        SafeRegistryHandle root;
        if (hive == RegistryHive.LocalMachine)
        {
            root = new SafeRegistryHandle(Native.HkeyLocalMachine, ownsHandle: false);
        }
        else
        {
            var error = Advapi32.RegOpenKeyEx(new SafeRegistryHandle(Native.HkeyUsers, ownsHandle: false), environment.CurrentUserSid, 0, Native.KeyNotify | Native.KeyWow64_64Key, out root);
            if (error != Win32Error.Success)
            {
                root.Dispose();
                throw NativeErrorMapper.Win32Exception(error, display);
            }
        }

        Shared? created = null;
        var watcher = new RegistryKeyWatcher(root, hive == RegistryHive.CurrentUser, physical, display, () => Fan(created, c => c.Changed()), e => Fan(created, c => c.Broken(e)));
        created = new Shared { Watcher = watcher };
        return created;
    }

    private void Fan(Shared? shared, Action<(Action Changed, Action<Exception> Broken)> call)
    {
        if (shared is null)
        {
            return; // a signal before the registration completed: the first read happens after Subscribe anyway
        }

        List<(Action Changed, Action<Exception> Broken)> consumers;
        lock (_gate)
        {
            consumers = [.. shared.Consumers];
        }

        foreach (var consumer in consumers)
        {
            call(consumer);
        }
    }

    private void Release(string key, (Action, Action<Exception>) consumer)
    {
        RegistryKeyWatcher? toDispose = null;
        lock (_gate)
        {
            if (_shared.TryGetValue(key, out var shared))
            {
                shared.Consumers.Remove(consumer);
                if (shared.Consumers.Count == 0)
                {
                    _shared.Remove(key);
                    toDispose = shared.Watcher;
                }
            }
        }

        toDispose?.Dispose();
    }
}
