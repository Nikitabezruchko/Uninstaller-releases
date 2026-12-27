using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.Processes;

/// <summary>Tells whether the processes of a job show a window. Read-only: windows are only enumerated.</summary>
internal static unsafe partial class JobWindows
{
    private const int BasicProcessIdList = 3;
    private const int MaxProcesses = 1024;

    /// <summary>Null when the processes of the job cannot be listed.</summary>
    internal static bool? Any(SafeFileHandle job)
    {
        // JOBOBJECT_BASIC_PROCESS_ID_LIST: two DWORD counters, then pointer-sized ids.
        var headerSlots = 8 / sizeof(nuint);
        var buffer = new nuint[headerSlots + MaxProcesses];
        var pids = new HashSet<uint>();
        fixed (nuint* data = buffer)
        {
            if (QueryInformationJobObject(job, BasicProcessIdList, data, buffer.Length * sizeof(nuint), 0) == 0)
            {
                return null;
            }

            var listed = (int)Math.Min(((uint*)data)[1], MaxProcesses);
            for (var i = 0; i < listed; i++)
            {
                pids.Add((uint)buffer[headerSlots + i]);
            }
        }

        // Walking FindWindowEx needs no callback; a window that vanishes on the way ends the walk early, the next report corrects it.
        for (nint window = 0; (window = FindWindowExW(0, window, 0, 0)) != 0;)
        {
            // Some frameworks keep a visible window of zero size: the user does not see it.
            if (IsWindowVisible(window) != 0 && GetWindowThreadProcessId(window, out var pid) != 0 && pids.Contains(pid)
                && GetWindowRect(window, out var rect) != 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                return true;
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int QueryInformationJobObject(SafeFileHandle job, int infoClass, void* info, int size, nint returned);

    [LibraryImport("user32.dll")]
    private static partial nint FindWindowExW(nint parent, nint after, nint className, nint title);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint pid);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowRect(nint window, out Rect rect);
}
