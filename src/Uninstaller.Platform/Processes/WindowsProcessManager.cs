using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Processes;

public sealed partial class WindowsProcessManager : IProcessManager
{
    public Task<ProcessSnapshot> ListAsync(CancellationToken ct) => Task.Run(() =>
    {
        using var self = Process.GetCurrentProcess();
        var sid = ReadSid(self);
        var instances = new List<ProcessInstance>();
        var inaccessible = 0;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (process.Id != self.Id && process.SessionId == self.SessionId)
                    {
                        instances.Add(Read(process));
                    }
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    inaccessible++;
                }
            }

            return new ProcessSnapshot(self.Id, self.SessionId, sid, [.. instances], inaccessible);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }, ct);

    public Task<ProcessPaths> ListPathsAsync(CancellationToken ct) => Task.Run(() =>
    {
        var paths = new List<string>();
        var unreadable = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                ct.ThrowIfCancellationRequested();
                if (ImagePath(process.Id) is { } path)
                {
                    paths.Add(path);
                }
                else
                {
                    unreadable.Add(process.ProcessName);
                }
            }
        }

        return new ProcessPaths([.. paths], [.. unreadable]);
    }, ct);

    /// <summary>With the least access there is: it also works for most protected processes.</summary>
    private static string? ImagePath(int id)
    {
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, 0, (uint)id);
        var path = new char[32768];
        var length = (uint)path.Length;
        return !handle.IsInvalid && QueryFullProcessImageNameW(handle, 0, path, ref length) != 0 && length > 0 ? new string(path, 0, (int)length) : null;
    }

    public Task<CloseResult> CloseAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (expected.Pid == self.Id || expected.Session <= 0 || expected.Session != self.SessionId || expected.Sid != ReadSid(self))
            {
                return CloseResult.Changed;
            }

            using var process = Process.GetProcessById(expected.Pid);
            // Keep the process handle open throughout validation, window lookup and waiting.
            if (Read(process) != expected || process.HasExited)
            {
                return CloseResult.Changed;
            }

            var window = process.MainWindowHandle;
            if (window == 0 || IsWindowEnabled(window) == 0)
            {
                return CloseResult.Refused;
            }

            ct.ThrowIfCancellationRequested();
            if (process.HasExited || GetWindowThreadProcessId(window, out var owner) == 0 || owner != expected.Pid)
            {
                return CloseResult.Changed;
            }

            ct.ThrowIfCancellationRequested();
            const uint wmClose = 0x0010;
            if (PostMessageW(window, wmClose, 0, 0) == 0)
            {
                return CloseResult.Refused;
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                return CloseResult.Closed;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return CloseResult.TimedOut;
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return CloseResult.Unavailable;
        }
    }, ct);

    public Task<CloseResult> TerminateAsync(ProcessInstance expected, TimeSpan timeout, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (expected.Pid == self.Id || expected.Session <= 0 || expected.Session != self.SessionId || expected.Sid != ReadSid(self))
            {
                return CloseResult.Changed;
            }

            using var process = Process.GetProcessById(expected.Pid);
            // Read() opens process.SafeHandle; that very handle is terminated, so a reused id cannot be hit.
            if (Read(process) != expected || process.HasExited)
            {
                return CloseResult.Changed;
            }

            ct.ThrowIfCancellationRequested();
            if (TerminateProcess(process.SafeHandle, 1) == 0)
            {
                return CloseResult.Refused;
            }

            // The process is already being ended: "Stop" no longer applies to it, so the true outcome gets into the journal.
            using var wait = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                return CloseResult.Closed;
            }
            catch (OperationCanceledException)
            {
                return CloseResult.TimedOut;
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return CloseResult.Unavailable;
        }
    }, ct);

    public Task<bool> HasExitedAsync(ProcessInstance expected, TimeSpan wait, CancellationToken ct) => Task.Run(async () =>
    {
        var waited = Stopwatch.StartNew();
        while (!Ended(expected))
        {
            if (waited.Elapsed >= wait)
            {
                return false;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return true;
    }, ct);

    private static bool Ended(ProcessInstance expected)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(expected.Pid);
        }
        catch (ArgumentException)
        {
            return true; // no process with this id
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return false;
        }

        using (process)
        {
            try
            {
                // Another start time: the id was given to a new process, so ours is gone.
                return process.StartTime.ToUniversalTime().Ticks != expected.StartTimeUtcTicks || process.HasExited;
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                return false;
            }
        }
    }

    private static bool Unavailable(Exception ex) =>
        ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException or UnauthorizedAccessException
            or System.Security.SecurityException;

    internal static ProcessInstance Read(Process process)
    {
        var sid = ReadSid(process);
        var path = new char[32768];
        var length = (uint)path.Length;
        if (QueryFullProcessImageNameW(process.SafeHandle, 0, path, ref length) == 0 || process.HasExited)
        {
            throw new InvalidOperationException("Process image unavailable.");
        }

        return new(process.Id, process.StartTime.ToUniversalTime().Ticks, process.SessionId, sid, new string(path, 0, (int)length));
    }

    private static string ReadSid(Process process)
    {
        const uint tokenQuery = 8;
        if (OpenProcessToken(process.SafeHandle, tokenQuery, out var token) == 0)
        {
            throw new InvalidOperationException("Process token unavailable.");
        }

        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            return identity.User?.Value ?? throw new InvalidOperationException("Process owner unavailable.");
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, int inherit, uint id);

    [LibraryImport("kernel32.dll")]
    private static partial int TerminateProcess(SafeProcessHandle process, uint exitCode);

    [LibraryImport("advapi32.dll")]
    private static partial int OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] path, ref uint length);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint pid);

    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint window, uint message, nuint wParam, nint lParam);
}
