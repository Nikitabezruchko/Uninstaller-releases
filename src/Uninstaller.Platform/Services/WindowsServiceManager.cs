using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Services;

/// <summary>
/// Services and drivers through the Service Control Manager. Reading (F-032): the manager is opened with SC_MANAGER_ENUMERATE_SERVICE,
/// a service with SERVICE_QUERY_CONFIG; nothing is started, stopped, changed or run. The constructor touches nothing. Stopped and
/// disabled services are listed too. The binary path is returned raw (not expanded).
/// </summary>
internal sealed partial class WindowsServiceManager(IRegistry registry) : IServiceManager
{
    public Task<IReadOnlyList<ServiceListing>> GetServicesAsync(CancellationToken ct) => Task.Run(() => List(ct), ct);

    public Task<ServiceConfiguration?> GetConfigurationAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => Query(name, ct), ct);
    }

    /// <summary>R1-4: ONE handle of the manager for the whole pass; an unreadable service is its own entry, the rest are read.</summary>
    public Task<IReadOnlyList<ServiceRead>> GetConfigurationsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        return Task.Run(() => QueryMany(names, ct), ct);
    }

    /// <summary>Bit mask, not equality: 0x110 (interactive) and the per-user own-process types are still own-process.</summary>
    internal static ServiceKind KindOf(uint type) => ServiceTypes.KindOf(type);

    private static IReadOnlyList<ServiceRead> QueryMany(IReadOnlyList<string> names, CancellationToken ct)
    {
        var manager = OpenManager(Scm.ManagerEnumerateService);
        try
        {
            var result = new List<ServiceRead>(names.Count);
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    result.Add(new ServiceRead(name, QueryWith(manager, name), null));
                }
                catch (SystemIoException e)
                {
                    result.Add(new ServiceRead(name, null, e.Kind));
                }
            }

            return result;
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    private static nint OpenManager(uint access)
    {
        var manager = Scm.OpenSCManager(null, null, access);
        return manager != 0
            ? manager
            : throw NativeErrorMapper.Win32Exception(Marshal.GetLastWin32Error(), "SCM", "The service manager cannot be opened.");
    }

    private static unsafe IReadOnlyList<ServiceListing> List(CancellationToken ct)
    {
        var manager = Scm.OpenSCManager(null, null, Scm.ManagerEnumerateService);
        if (manager == 0)
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastWin32Error(), "SCM", "The service manager cannot be opened.");
        }

        try
        {
            var result = new List<ServiceListing>();
            byte[] buffer = new byte[64 * 1024];
            uint resume = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                bool ok;
                uint needed;
                uint returned;
                fixed (byte* p = buffer)
                {
                    ok = Scm.EnumServicesStatusEx(manager, Scm.InfoLevelProcess, Scm.TypeWin32 | Scm.TypeDriver, Scm.StateAll, p,
                        (uint)buffer.Length, out needed, out returned, ref resume, null);
                    var error = Marshal.GetLastWin32Error();
                    if (!ok && error != Scm.ErrorMoreData)
                    {
                        throw NativeErrorMapper.Win32Exception(error, "SCM", "The services cannot be listed.");
                    }

                    var entries = (Scm.EnumServiceStatusProcess*)p;
                    for (var i = 0; i < returned; i++)
                    {
                        if (Marshal.PtrToStringUni(entries[i].ServiceName) is { Length: > 0 } name)
                        {
                            result.Add(new ServiceListing(name, KindOf(entries[i].ServiceType)));
                        }
                    }
                }

                if (!ok && returned == 0 && needed > buffer.Length)
                {
                    buffer = new byte[needed];
                }

                if (ok)
                {
                    return result;
                }
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    private static ServiceConfiguration? Query(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerEnumerateService);
        try
        {
            return QueryWith(manager, name);
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    private static unsafe ServiceConfiguration? QueryWith(nint manager, string name)
    {
        var service = Scm.OpenService(manager, name, Scm.ServiceQueryConfig);
        if (service == 0)
        {
            var error = Marshal.GetLastWin32Error();
            return error == Scm.ErrorServiceDoesNotExist ? null : throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be opened.");
        }

        try
        {
            var buffer = new byte[8 * 1024];
            fixed (byte* p = buffer)
            {
                if (!Scm.QueryServiceConfig(service, p, (uint)buffer.Length, out var needed))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != Scm.ErrorInsufficientBuffer)
                    {
                        throw NativeErrorMapper.Win32Exception(error, name, "The service configuration cannot be read.");
                    }

                    buffer = new byte[needed];
                }
                else
                {
                    return Read(name, p);
                }
            }

            fixed (byte* p = buffer)
            {
                return Scm.QueryServiceConfig(service, p, (uint)buffer.Length, out _)
                    ? Read(name, p)
                    : throw NativeErrorMapper.Win32Exception(Marshal.GetLastWin32Error(), name, "The service configuration cannot be read.");
            }
        }
        finally
        {
            Scm.CloseServiceHandle(service);
        }
    }

    private static unsafe ServiceConfiguration Read(string name, byte* p)
    {
        var config = (Scm.QueryServiceConfigW*)p;
        return new ServiceConfiguration(name, KindOf(config->ServiceType), Marshal.PtrToStringUni(config->BinaryPathName));
    }
}
