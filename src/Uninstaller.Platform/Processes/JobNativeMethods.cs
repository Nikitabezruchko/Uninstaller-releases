using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.Processes;

internal static unsafe partial class JobNativeMethods
{
    internal const uint ExtendedStartupInfoPresent = 0x80000;
    internal const nuint JobList = 0x2000D;
    internal const int BasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedData, StdIn, StdOut, StdErr;
        public void* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInfo
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeFileHandle CreateJobObjectW(nint security, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int InitializeProcThreadAttributeList(void* list, uint count, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int UpdateProcThreadAttribute(void* list, uint flags, nuint attribute, nint* value,
        nuint size, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    internal static partial void DeleteProcThreadAttributeList(void* list);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial int CreateProcessW(string application, char* command, nint processSecurity, nint threadSecurity,
        int inherit, uint flags, nint environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int QueryInformationJobObject(SafeFileHandle job, int infoClass, out Accounting info, int size, nint returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial int GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
}
