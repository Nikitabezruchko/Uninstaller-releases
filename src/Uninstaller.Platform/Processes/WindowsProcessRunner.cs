using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using static Uninstaller.Platform.Processes.JobNativeMethods;

namespace Uninstaller.Platform.Processes;

public sealed class WindowsProcessRunner(TimeProvider time) : IProcessRunner
{
    public Task<ProcessRunResult> RunAsync(string executable, string arguments, IProgress<UninstallerProgress>? waiting, CancellationToken ct) =>
        Task.Run(() => RunCoreAsync(executable, arguments, waiting, ct), ct);

    private async Task<ProcessRunResult> RunCoreAsync(string executable, string arguments, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        // A fresh job has no kill-on-close limit. Closing our handles only stops observation.
        using var job = CreateJobObjectW(0, 0);
        if (job.IsInvalid)
        {
            return new(ProcessRunState.StartFailed, SystemError: Marshal.GetLastPInvokeError());
        }

        SafeProcessHandle root;
        try
        {
            root = Start(job, executable, arguments, ct);
        }
        catch (Win32Exception ex)
        {
            return new(ProcessRunState.StartFailed, SystemError: ex.NativeErrorCode);
        }

        using (root)
        {
            var start = time.GetTimestamp();
            var nextReport = TimeSpan.Zero;
            var childrenOutlivedRoot = false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var elapsed = time.GetElapsedTime(start);
                    if (elapsed >= nextReport)
                    {
                        try
                        {
                            waiting?.Report(new(elapsed, JobWindows.Any(job)));
                        }
                        catch (Exception)
                        {
                            // A broken observer must not terminate job monitoring or suppress the final journal entry.
                            waiting = null;
                        }

                        nextReport = elapsed + TimeSpan.FromMilliseconds(500);
                    }

                    // Asked before the job. The job may still count a root that has just ended: then the flag is set for a lone process
                    // too, which only leads to the question (F-057 FR-5).
                    var rootEnded = GetExitCodeProcess(root, out var current) != 0 && current != StillActive;
                    if (QueryInformationJobObject(job, BasicAccountingInformation, out var info, Marshal.SizeOf<Accounting>(), 0) == 0)
                    {
                        return new(ProcessRunState.WaitFailed, SystemError: Marshal.GetLastPInvokeError());
                    }

                    if (info.ActiveProcesses == 0)
                    {
                        return GetExitCodeProcess(root, out var exitCode) != 0
                            ? new(ProcessRunState.Completed, exitCode, ChildrenOutlivedRoot: childrenOutlivedRoot)
                            : new(ProcessRunState.WaitFailed, SystemError: Marshal.GetLastPInvokeError());
                    }

                    childrenOutlivedRoot |= rootEnded;
                    await Task.Delay(TimeSpan.FromMilliseconds(100), time, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Leave both the root and all descendants running.
            }

            return new(ProcessRunState.WaitStopped);
        }
    }

    private const int StillActive = 259;

    private static unsafe SafeProcessHandle Start(SafeFileHandle job, string executable, string arguments, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.IndexOfAny(['"', '\0']) >= 0 || arguments.Contains('\0'))
        {
            throw new Win32Exception(87); // ERROR_INVALID_PARAMETER
        }

        var command = ("\"" + executable + "\"" + (arguments.Length == 0 ? "" : " " + arguments) + "\0").ToCharArray();
        nuint size = 0;
        InitializeProcThreadAttributeList(null, 1, 0, ref size);
        if (size == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        // JOB_LIST binds the root before it can create children, even if it exits immediately.
        var list = NativeMemory.Alloc(size);
        try
        {
            if (InitializeProcThreadAttributeList(list, 1, 0, ref size) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                var handle = job.DangerousGetHandle();
                if (UpdateProcThreadAttribute(list, 0, JobList, &handle, (nuint)sizeof(nint), 0, 0) == 0)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                var startup = new StartupInfoEx { Size = (uint)sizeof(StartupInfoEx), Attributes = list, Flags = 1, ShowWindow = 1 };
                ct.ThrowIfCancellationRequested();
                fixed (char* buffer = command)
                {
                    if (CreateProcessW(executable, buffer, 0, 0, 0, ExtendedStartupInfoPresent, 0,
                        Path.GetDirectoryName(executable)!, ref startup, out var process) == 0)
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }

                    using var thread = new SafeWaitHandle(process.Thread, ownsHandle: true);
                    return new SafeProcessHandle(process.Process, ownsHandle: true);
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
                GC.KeepAlive(job);
            }
        }
        finally
        {
            NativeMemory.Free(list);
        }
    }
}
