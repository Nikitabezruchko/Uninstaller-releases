using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>Service Control Manager imports (advapi32): the read side (F-032) and the write side of F-050 (stop, delete, create).</summary>
internal static unsafe partial class Scm
{
    private const string Dll = "advapi32.dll";

    public const uint ManagerEnumerateService = 0x0004;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint TypeWin32 = 0x30;
    public const uint TypeDriver = 0x0B;
    public const uint StateAll = 3;
    public const int InfoLevelProcess = 0;
    public const int ErrorMoreData = 234;
    public const int ErrorInsufficientBuffer = 122;
    public const int ErrorServiceDoesNotExist = 1060;

    /// <summary>ENUM_SERVICE_STATUS_PROCESSW (the strings point into the same buffer).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EnumServiceStatusProcess
    {
        public nint ServiceName;
        public nint DisplayName;
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    /// <summary>QUERY_SERVICE_CONFIGW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct QueryServiceConfigW
    {
        public uint ServiceType;
        public uint StartType;
        public uint ErrorControl;
        public nint BinaryPathName;
        public nint LoadOrderGroup;
        public uint TagId;
        public nint Dependencies;
        public nint ServiceStartName;
        public nint DisplayName;
    }

    [LibraryImport(Dll, EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport(Dll, EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport(Dll, EntryPoint = "EnumServicesStatusExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumServicesStatusEx(nint manager, int infoLevel, uint serviceType, uint serviceState, byte* buffer, uint size,
        out uint needed, out uint returned, ref uint resume, string? group);

    [LibraryImport(Dll, EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceConfig(nint service, byte* buffer, uint size, out uint needed);

    [LibraryImport(Dll, EntryPoint = "CloseServiceHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseServiceHandle(nint handle);

    // ---- F-050: the write side (stop, delete, create) and the full configuration. Used ONLY by WindowsServiceManager, which the
    // quarantine calls only after the copy is verified (architecture test). Tests never run them on a real machine (S-17). ----

    public const uint ManagerConnect = 0x0001;
    public const uint ManagerCreateService = 0x0002;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceEnumerateDependents = 0x0008;
    public const uint ServiceStop = 0x0020;
    public const uint ServiceAllAccess = 0x000F01FF;
    public const uint AccessDelete = 0x00010000;
    public const uint AccessReadControl = 0x00020000;
    public const uint DaclSecurityInformation = 0x00000004;
    public const int ControlStop = 1;
    public const uint StateActive = 1;
    public const uint StateStopped = 1;
    public const uint AcceptStop = 1;
    public const int InfoLevelStatusProcess = 0;
    public const int ErrorInvalidLevel = 124;
    public const int ErrorDependentServicesRunning = 1051;
    public const int ErrorInvalidServiceControl = 1052;
    public const int ErrorServiceCannotAcceptControl = 1061;
    public const int ErrorServiceNotActive = 1062;
    public const int ErrorServiceMarkedForDelete = 1072;
    public const int ErrorServiceExists = 1073;

    public const uint Config2Description = 1;
    public const uint Config2FailureActions = 2;
    public const uint Config2DelayedAutoStart = 3;
    public const uint Config2FailureActionsFlag = 4;
    public const uint Config2SidInfo = 5;
    public const uint Config2RequiredPrivileges = 6;
    public const uint Config2Preshutdown = 7;
    public const uint Config2Trigger = 8;
    public const uint Config2LaunchProtected = 12;

    /// <summary>SERVICE_STATUS_PROCESS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    /// <summary>SERVICE_STATUS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    /// <summary>ENUM_SERVICE_STATUSW (the strings point into the same buffer).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EnumServiceStatus
    {
        public nint ServiceName;
        public nint DisplayName;
        public ServiceStatus Status;
    }

    /// <summary>SERVICE_FAILURE_ACTIONSW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FailureActions
    {
        public uint ResetPeriod;
        public nint RebootMessage;
        public nint Command;
        public uint ActionCount;
        public nint Actions;
    }

    /// <summary>SC_ACTION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ScAction
    {
        public uint Type;
        public uint Delay;
    }

    [LibraryImport(Dll, EntryPoint = "QueryServiceStatusEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceStatusEx(nint service, int infoLevel, byte* buffer, uint size, out uint needed);

    [LibraryImport(Dll, EntryPoint = "ControlService", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ControlService(nint service, int control, out ServiceStatus status);

    [LibraryImport(Dll, EntryPoint = "EnumDependentServicesW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumDependentServices(nint service, uint state, byte* buffer, uint size, out uint needed, out uint returned);

    [LibraryImport(Dll, EntryPoint = "DeleteService", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteService(nint service);

    [LibraryImport(Dll, EntryPoint = "CreateServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateService(nint manager, string name, string? displayName, uint access, uint serviceType, uint startType,
        uint errorControl, string? binaryPath, string? loadOrderGroup, nint tagId, char* dependencies, string? startName, string? password);

    [LibraryImport(Dll, EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceConfig2(nint service, uint level, byte* buffer, uint size, out uint needed);

    [LibraryImport(Dll, EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ChangeServiceConfig2(nint service, uint level, void* info);

    [LibraryImport(Dll, EntryPoint = "QueryServiceObjectSecurity", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryServiceObjectSecurity(nint service, uint information, byte* descriptor, uint size, out uint needed);

    [LibraryImport(Dll, EntryPoint = "SetServiceObjectSecurity", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetServiceObjectSecurity(nint service, uint information, byte* descriptor);
}
