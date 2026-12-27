using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Services;

/// <summary>
/// F-050: the full configuration of ONE service and stop / delete / create. One handle of the manager per call. Called only from the
/// quarantine after a verified copy (S-12, architecture test); no test runs it on a real machine (S-17). Nothing here kills a process
/// or starts a service; no password is ever read, stored or passed.
/// </summary>
internal sealed partial class WindowsServiceManager
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public Task<ServiceDetails?> GetDetailsAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => Details(registry, name, ct), ct);
    }

    public Task<IReadOnlyList<string>> GetDependentsAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => Dependents(name, ct), ct);
    }

    public Task<ServiceStopResult> StopAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => Stop(name, timeout, ct), ct);
    }

    public Task<ServiceDeleteResult> DeleteAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => Delete(name, ct), ct);
    }

    public Task<ServiceCreateResult> CreateAsync(ServiceDetails details, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(details);
        return Task.Run(() => Create(details, ct), ct);
    }

    private static ServiceRunState StateOf(uint state) => state switch
    {
        1 => ServiceRunState.Stopped,
        2 => ServiceRunState.StartPending,
        3 => ServiceRunState.StopPending,
        4 => ServiceRunState.Running,
        5 => ServiceRunState.ContinuePending,
        6 => ServiceRunState.PausePending,
        7 => ServiceRunState.Paused,
        _ => ServiceRunState.Unknown,
    };

    private static ServiceDetails Marked(string name) =>
        new(name, 0, 0, 0, null, null, [], null, null, null, false, 0, [], null, null, null, ServiceRunState.Unknown, ["MarkedForDeletion"], MarkedForDeletion: true);

    // ---- reading ----

    private static ServiceDetails? Details(IRegistry registry, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerConnect);
        try
        {
            var service = Scm.OpenService(manager, name, Scm.ServiceQueryConfig | Scm.ServiceQueryStatus | Scm.AccessReadControl);
            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                return error switch
                {
                    Scm.ErrorServiceDoesNotExist => null,
                    Scm.ErrorServiceMarkedForDelete => Marked(name),
                    _ => throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be opened."),
                };
            }

            try
            {
                return ReadDetails(registry, service, name);
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    private static unsafe ServiceDetails ReadDetails(IRegistry registry, nint service, string name)
    {
        var buffer = new byte[8 * 1024];
        (Scm.QueryServiceConfigW Config, string? Binary, string? Group, string? Account, string? Display, IReadOnlyList<string> Dependencies) read;
        fixed (byte* p = buffer)
        {
            var ok = Scm.QueryServiceConfig(service, p, (uint)buffer.Length, out var needed);
            var error = Marshal.GetLastWin32Error();
            if (!ok && error == Scm.ErrorServiceMarkedForDelete)
            {
                return Marked(name);
            }

            if (!ok && error != Scm.ErrorInsufficientBuffer)
            {
                throw NativeErrorMapper.Win32Exception(error, name, "The service configuration cannot be read.");
            }

            if (ok)
            {
                read = Unpack(p);
            }
            else
            {
                buffer = new byte[needed];
                fixed (byte* big = buffer)
                {
                    read = Scm.QueryServiceConfig(service, big, (uint)buffer.Length, out _)
                        ? Unpack(big)
                        : throw NativeErrorMapper.Win32Exception(Marshal.GetLastWin32Error(), name, "The service configuration cannot be read.");
                }
            }
        }

        var bad = new List<string>();
        var state = ReadState(service, name);
        var description = Config2(service, Scm.Config2Description, bad, "Description", p => Marshal.PtrToStringUni(*(nint*)p));
        var delayed = Config2(service, Scm.Config2DelayedAutoStart, bad, "DelayedAutoStart", p => *(int*)p != 0);
        var sid = Config2(service, Scm.Config2SidInfo, bad, "SidType", p => *(uint*)p);
        var privileges = Config2(service, Scm.Config2RequiredPrivileges, bad, "RequiredPrivileges", p => MultiString(*(nint*)p)) ?? [];
        var preshutdown = Config2(service, Scm.Config2Preshutdown, bad, "Preshutdown", p => (uint?)*(uint*)p);
        if (Config2(service, Scm.Config2Trigger, bad, "Triggers", p => *(uint*)p) is > 0)
        {
            bad.Add("Triggers");
        }

        if (Config2(service, Scm.Config2LaunchProtected, bad, "LaunchProtected", p => *(uint*)p) is > 0)
        {
            bad.Add("LaunchProtected");
        }

        var failure = ReadFailure(service, bad);
        var security = ReadSecurity(service, bad);
        if (CheckRegistryKey(registry, name, bad))
        {
            return Marked(name);
        }

        return new ServiceDetails(name, read.Config.ServiceType, read.Config.StartType, read.Config.ErrorControl, read.Binary, read.Group,
            read.Dependencies, read.Account, read.Display, description, delayed, sid, privileges, preshutdown, failure, security, state, bad);
    }

    /// <summary>
    /// Values the SCM itself writes into the key of a service; the copy carries them (the SCM API fields). Two are special: "Tag" is not here,
    /// because the copy does not hold it; "WOW64" is lost, but it only redirects paths inside the Windows folder, and such a service is never removed (S-03).
    /// </summary>
    private static readonly HashSet<string> ScmValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "Type", "Start", "ErrorControl", "ImagePath", "DisplayName", "Description", "ObjectName", "DependOnService", "DependOnGroup",
        "Group", "DelayedAutostart", "FailureActions", "FailureCommand", "FailureActionsOnNonCrashFailures", "RebootMessage",
        "RequiredPrivileges", "ServiceSidType", "PreshutdownTimeout", "WOW64",
    };

    /// <summary>
    /// S-12: DeleteService removes the WHOLE registry key of the service. The copy holds only what the SCM API returns, so anything
    /// else in the key (a Parameters subkey, an Environment value, own values of the program) would be lost for good while the restore
    /// would report success. Such a service is marked unrestorable (it is then never removed). Read-only, 64-bit view;
    /// fail-closed: a key that cannot be read or is missing, or an unknown control set, is "Unreadable:Registry".
    /// True: the service is marked for deletion. While somebody holds a handle of it, Windows only writes "DeleteFlag" into the key: opening
    /// and reading the service still work and do not tell (P-86 safety S1-1).
    /// </summary>
    internal static bool CheckRegistryKey(IRegistry registry, string name, List<string> bad)
    {
        // No link, no odd name: the name goes into a path as one segment.
        if (name.Contains('\\', StringComparison.Ordinal) || name.Contains('/', StringComparison.Ordinal))
        {
            bad.Add(ServiceDetails.UnreadableKey);
            return false;
        }

        try
        {
            var path = ControlSet.Path(registry, @"Services\" + name);
            if (!registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry64, path))
            {
                bad.Add(ServiceDetails.UnreadableKey);
                return false;
            }

            foreach (var value in registry.GetValueNames(RegistryHive.LocalMachine, RegistryView.Registry64, path))
            {
                if (value.Equals("DeleteFlag", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!ScmValues.Contains(value))
                {
                    bad.Add("RegistryValue:" + value);
                }
            }

            foreach (var subKey in registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, path))
            {
                if (subKey.Equals("Security", StringComparison.OrdinalIgnoreCase))
                {
                    continue; // the DACL is in the copy (SecurityDescriptor)
                }

                if (subKey.Equals("Enum", StringComparison.OrdinalIgnoreCase)
                    && registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, path + @"\" + subKey).Count == 0)
                {
                    continue; // bookkeeping of the service itself, nothing of the program
                }

                bad.Add("RegistrySubKey:" + subKey);
            }
        }
        catch (SystemIoException)
        {
            bad.Add(ServiceDetails.UnreadableKey);
        }

        return false;
    }

    private static unsafe (Scm.QueryServiceConfigW Config, string? Binary, string? Group, string? Account, string? Display, IReadOnlyList<string> Dependencies) Unpack(byte* p)
    {
        var config = *(Scm.QueryServiceConfigW*)p;
        return (config, Marshal.PtrToStringUni(config.BinaryPathName),
            Marshal.PtrToStringUni(config.LoadOrderGroup) is { Length: > 0 } group ? group : null,
            Marshal.PtrToStringUni(config.ServiceStartName), Marshal.PtrToStringUni(config.DisplayName), MultiString(config.Dependencies));
    }

    /// <summary>A double-null terminated list of strings (dependencies, privileges).</summary>
    private static unsafe IReadOnlyList<string> MultiString(nint pointer)
    {
        var list = new List<string>();
        if (pointer == 0)
        {
            return list;
        }

        var current = (char*)pointer;
        while (*current != '\0')
        {
            var text = new string(current);
            list.Add(text);
            current += text.Length + 1;
        }

        return list;
    }

    private static unsafe ServiceRunState ReadState(nint service, string name) => StateOf(StatusOf(service, name).CurrentState);

    private static unsafe Scm.ServiceStatusProcess StatusOf(nint service, string name)
    {
        var buffer = new byte[Marshal.SizeOf<Scm.ServiceStatusProcess>()];
        fixed (byte* p = buffer)
        {
            return Scm.QueryServiceStatusEx(service, Scm.InfoLevelStatusProcess, p, (uint)buffer.Length, out _)
                ? *(Scm.ServiceStatusProcess*)p
                : throw NativeErrorMapper.Win32Exception(Marshal.GetLastWin32Error(), name, "The service state cannot be read.");
        }
    }

    /// <summary>One QueryServiceConfig2 level. The result holds pointers into its own buffer, so it is decoded here, while the
    /// native buffer is alive. A level this system does not know is "no value"; any other failure marks the service unrestorable.</summary>
    private static unsafe T? Config2<T>(nint service, uint level, List<string> bad, string label, Func<nint, T> decode)
    {
        uint size = 1024;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = (byte*)NativeMemory.AllocZeroed(size);
            try
            {
                if (Scm.QueryServiceConfig2(service, level, buffer, size, out var needed))
                {
                    return decode((nint)buffer);
                }

                var error = Marshal.GetLastWin32Error();
                if (error == Scm.ErrorInsufficientBuffer && needed > size)
                {
                    size = needed;
                    continue;
                }

                if (error != Scm.ErrorInvalidLevel)
                {
                    bad.Add("Unreadable:" + label);
                }

                return default;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }

        bad.Add("Unreadable:" + label);
        return default;
    }

    private static unsafe ServiceFailureSettings? ReadFailure(nint service, List<string> bad)
    {
        var read = Config2(service, Scm.Config2FailureActions, bad, "FailureActions", p =>
        {
            var f = *(Scm.FailureActions*)p;
            var list = new List<ServiceFailureAction>();
            for (var i = 0; i < f.ActionCount && f.Actions != 0; i++)
            {
                var a = ((Scm.ScAction*)f.Actions)[i];
                list.Add(new ServiceFailureAction(a.Type, a.Delay));
            }

            return new ServiceFailureSettings(f.ResetPeriod, Marshal.PtrToStringUni(f.RebootMessage), Marshal.PtrToStringUni(f.Command), list, false);
        });
        var nonCrash = Config2(service, Scm.Config2FailureActionsFlag, bad, "FailureActionsFlag", p => *(int*)p != 0);
        var empty = read is null || (read.Actions.Count == 0 && string.IsNullOrEmpty(read.RebootMessage) && string.IsNullOrEmpty(read.Command) && read.ResetPeriodSeconds == 0);
        return empty && !nonCrash ? null : (read ?? new ServiceFailureSettings(0, null, null, [], false)) with { OnNonCrashFailures = nonCrash };
    }

    private static unsafe string? ReadSecurity(nint service, List<string> bad)
    {
        var buffer = new byte[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            fixed (byte* p = buffer)
            {
                if (Scm.QueryServiceObjectSecurity(service, Scm.DaclSecurityInformation, p, (uint)buffer.Length, out var needed))
                {
                    return new RawSecurityDescriptor(buffer, 0).GetSddlForm(AccessControlSections.Access);
                }

                if (Marshal.GetLastWin32Error() != Scm.ErrorInsufficientBuffer || needed <= buffer.Length)
                {
                    break;
                }

                buffer = new byte[needed];
            }
        }

        bad.Add("Unreadable:SecurityDescriptor");
        return null;
    }

    private static unsafe IReadOnlyList<string> Dependents(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerConnect);
        try
        {
            var service = Scm.OpenService(manager, name, Scm.ServiceEnumerateDependents);
            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                return error is Scm.ErrorServiceDoesNotExist or Scm.ErrorServiceMarkedForDelete
                    ? []
                    : throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be opened.");
            }

            try
            {
                uint size = 0;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var buffer = (byte*)NativeMemory.AllocZeroed(Math.Max(size, 1u));
                    try
                    {
                        if (Scm.EnumDependentServices(service, Scm.StateAll, buffer, size, out var needed, out var returned))
                        {
                            var result = new List<string>();
                            var entries = (Scm.EnumServiceStatus*)buffer;
                            for (var i = 0; i < returned; i++)
                            {
                                result.Add(Marshal.PtrToStringUni(entries[i].ServiceName) ?? string.Empty);
                            }

                            return result;
                        }

                        var failure = Marshal.GetLastWin32Error();
                        if (failure != Scm.ErrorMoreData)
                        {
                            throw NativeErrorMapper.Win32Exception(failure, name, "The dependent services cannot be listed.");
                        }

                        size = needed;
                    }
                    finally
                    {
                        NativeMemory.Free(buffer);
                    }
                }

                throw NativeErrorMapper.Create(IoErrorKind.CheckFailed, name, "The dependent services keep changing.");
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    // ---- stop / delete ----

    private static unsafe ServiceStopResult Stop(string name, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerConnect);
        try
        {
            var service = Scm.OpenService(manager, name, Scm.ServiceQueryStatus | Scm.ServiceStop);
            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                return error is Scm.ErrorServiceDoesNotExist or Scm.ErrorServiceMarkedForDelete
                    ? ServiceStopResult.NotFound
                    : throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be opened.");
            }

            try
            {
                var status = StatusOf(service, name);
                if (status.CurrentState == Scm.StateStopped)
                {
                    return ServiceStopResult.AlreadyStopped;
                }

                if (status.CurrentState != 3)
                {
                    // Only the graceful control request. A service that does not accept a stop is left alone (never killed).
                    if ((status.ControlsAccepted & Scm.AcceptStop) == 0)
                    {
                        return ServiceStopResult.Refused;
                    }

                    if (!Scm.ControlService(service, Scm.ControlStop, out _))
                    {
                        var error = Marshal.GetLastWin32Error();
                        return error switch
                        {
                            Scm.ErrorServiceNotActive => ServiceStopResult.AlreadyStopped,
                            Scm.ErrorServiceCannotAcceptControl or Scm.ErrorInvalidServiceControl or Scm.ErrorDependentServicesRunning => ServiceStopResult.Refused,
                            _ => throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be stopped."),
                        };
                    }
                }

                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < timeout)
                {
                    ct.ThrowIfCancellationRequested();
                    if (StatusOf(service, name).CurrentState == Scm.StateStopped)
                    {
                        return ServiceStopResult.Stopped;
                    }

                    Thread.Sleep(PollInterval);
                }

                return StatusOf(service, name).CurrentState == Scm.StateStopped ? ServiceStopResult.Stopped : ServiceStopResult.TimedOut;
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    private static ServiceDeleteResult Delete(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerConnect);
        try
        {
            var service = Scm.OpenService(manager, name, Scm.AccessDelete);
            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                return error == Scm.ErrorServiceDoesNotExist
                    ? ServiceDeleteResult.NotFound
                    : error == Scm.ErrorServiceMarkedForDelete
                        ? ServiceDeleteResult.Deleted
                        : throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be opened.");
            }

            try
            {
                if (!Scm.DeleteService(service))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != Scm.ErrorServiceMarkedForDelete)
                    {
                        throw NativeErrorMapper.Win32Exception(error, name, "The service cannot be deleted.");
                    }
                }

                return ServiceDeleteResult.Deleted;
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    // ---- create ----

    private static unsafe ServiceCreateResult Create(ServiceDetails details, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var manager = OpenManager(Scm.ManagerConnect | Scm.ManagerCreateService);
        try
        {
            var account = string.IsNullOrWhiteSpace(details.Account) || details.Account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
                ? null : details.Account;
            var dependencies = string.Concat(details.Dependencies.Select(d => d + '\0')) + '\0';
            nint service;
            fixed (char* deps = dependencies)
            {
                // No password is ever passed: only accounts that need none are restorable (checked by the caller). Never started.
                service = Scm.CreateService(manager, details.Name, details.DisplayName ?? details.Name, Scm.ServiceAllAccess, details.ServiceType,
                    details.StartType, details.ErrorControl, details.BinaryPath, details.LoadOrderGroup, 0,
                    details.Dependencies.Count == 0 ? null : deps, account, null);
            }

            if (service == 0)
            {
                var error = Marshal.GetLastWin32Error();
                throw error is Scm.ErrorServiceExists or Scm.ErrorServiceMarkedForDelete
                    ? NativeErrorMapper.Create(IoErrorKind.AlreadyExists, details.Name, "The service name is taken.", error)
                    : NativeErrorMapper.Win32Exception(error, details.Name, "The service cannot be created.");
            }

            try
            {
                return new ServiceCreateResult(Apply(service, details));
            }
            finally
            {
                Scm.CloseServiceHandle(service);
            }
        }
        finally
        {
            Scm.CloseServiceHandle(manager);
        }
    }

    /// <summary>The settings beyond CreateService. A failed one is reported, never undone by deleting the service (S-12).</summary>
    private static unsafe List<string> Apply(nint service, ServiceDetails details)
    {
        var notApplied = new List<string>();
        void Try(string label, Func<bool> action)
        {
            try
            {
                if (!action())
                {
                    notApplied.Add(label);
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or OverflowException)
            {
                notApplied.Add(label);
            }
        }

        if (!string.IsNullOrEmpty(details.Description))
        {
            Try("Description", () =>
            {
                var text = Marshal.StringToHGlobalUni(details.Description);
                try
                {
                    var info = new nint[] { text };
                    fixed (nint* p = info)
                    {
                        return Scm.ChangeServiceConfig2(service, Scm.Config2Description, p);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(text);
                }
            });
        }

        if (details.DelayedAutoStart)
        {
            Try("DelayedAutoStart", () =>
            {
                var flag = 1;
                return Scm.ChangeServiceConfig2(service, Scm.Config2DelayedAutoStart, &flag);
            });
        }

        if (details.SidType != 0)
        {
            Try("SidType", () =>
            {
                var sid = details.SidType;
                return Scm.ChangeServiceConfig2(service, Scm.Config2SidInfo, &sid);
            });
        }

        if (details.RequiredPrivileges.Count > 0)
        {
            Try("RequiredPrivileges", () =>
            {
                var text = Marshal.StringToHGlobalUni(string.Concat(details.RequiredPrivileges.Select(r => r + '\0')) + '\0');
                try
                {
                    var info = new nint[] { text };
                    fixed (nint* p = info)
                    {
                        return Scm.ChangeServiceConfig2(service, Scm.Config2RequiredPrivileges, p);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(text);
                }
            });
        }

        if (details.PreshutdownTimeoutMs is { } preshutdown)
        {
            Try("Preshutdown", () =>
            {
                var value = preshutdown;
                return Scm.ChangeServiceConfig2(service, Scm.Config2Preshutdown, &value);
            });
        }

        if (details.Failure is { } failure)
        {
            Try("FailureActions", () => ApplyFailure(service, failure));
        }

        if (details.SecurityDescriptor is { } sddl)
        {
            Try("SecurityDescriptor", () =>
            {
                var descriptor = new RawSecurityDescriptor(sddl);
                var bytes = new byte[descriptor.BinaryLength];
                descriptor.GetBinaryForm(bytes, 0);
                fixed (byte* p = bytes)
                {
                    return Scm.SetServiceObjectSecurity(service, Scm.DaclSecurityInformation, p);
                }
            });
        }

        return notApplied;
    }

    private static unsafe bool ApplyFailure(nint service, ServiceFailureSettings failure)
    {
        var reboot = failure.RebootMessage is null ? 0 : Marshal.StringToHGlobalUni(failure.RebootMessage);
        var command = failure.Command is null ? 0 : Marshal.StringToHGlobalUni(failure.Command);
        var actions = failure.Actions.Select(a => new Scm.ScAction { Type = a.Type, Delay = a.DelayMs }).ToArray();
        try
        {
            fixed (Scm.ScAction* list = actions)
            {
                var info = new Scm.FailureActions
                {
                    ResetPeriod = failure.ResetPeriodSeconds,
                    RebootMessage = reboot,
                    Command = command,
                    ActionCount = (uint)actions.Length,
                    Actions = actions.Length == 0 ? 0 : (nint)list,
                };
                var ok = Scm.ChangeServiceConfig2(service, Scm.Config2FailureActions, &info);
                var flag = failure.OnNonCrashFailures ? 1 : 0;
                return ok & Scm.ChangeServiceConfig2(service, Scm.Config2FailureActionsFlag, &flag);
            }
        }
        finally
        {
            if (reboot != 0)
            {
                Marshal.FreeHGlobal(reboot);
            }

            if (command != 0)
            {
                Marshal.FreeHGlobal(command);
            }
        }
    }
}
