using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Processes;

/// <summary>Starts the process with a primary token. Returns <c>null</c> on success, otherwise the Win32 error.</summary>
internal interface IUnelevatedProcessStarter
{
    int? Start(SafeFileHandle token, string executable, string arguments);
}

internal sealed unsafe class TokenProcessStarter : IUnelevatedProcessStarter
{
    public int? Start(SafeFileHandle token, string executable, string arguments)
    {
        // The executable is quoted, so the command line is parsed as "<exe>" + the caller's arguments; no shell is involved.
        var commandLine = ("\"" + executable + "\"" + (arguments.Length > 0 ? " " + arguments : string.Empty) + "\0").ToCharArray();
        var startup = new UnelevatedNative.StartupInfo { Cb = (uint)sizeof(UnelevatedNative.StartupInfo) };
        fixed (char* line = commandLine)
        {
            if (!UnelevatedNative.CreateProcessWithToken(token, 0, null, line, UnelevatedNative.CreateUnicodeEnvironment, 0,
                    Path.GetDirectoryName(executable), ref startup, out var info))
            {
                return System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            }

            UnelevatedNative.CloseHandle(info.Process);
            UnelevatedNative.CloseHandle(info.Thread);
            return null;
        }
    }
}

/// <summary>
/// F-068 FR-8: the app is elevated and a child would inherit that, so the launcher is started with the (non-elevated) token of the
/// user's shell. Fail-closed: no usable token (no shell, shell elevated, other user/session) → <see cref="UnelevatedStartState.NeedsUnelevated"/>
/// and nothing is started; the process is never started with this process's own (elevated) token. Nothing is waited for.
/// </summary>
public sealed class WindowsUnelevatedLauncher : IUnelevatedLauncher
{
    private const int ErrorInvalidParameter = 87;
    private readonly IShellTokenSource _tokens;
    private readonly IUnelevatedProcessStarter _starter;

    public WindowsUnelevatedLauncher() : this(new WindowsShellTokenSource(), new TokenProcessStarter())
    {
    }

    internal WindowsUnelevatedLauncher(IShellTokenSource tokens, IUnelevatedProcessStarter starter)
    {
        _tokens = tokens;
        _starter = starter;
    }

    public Task<UnelevatedStartResult> StartAsync(string executable, string arguments, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<UnelevatedStartResult>(ct);
        }

        if (string.IsNullOrWhiteSpace(executable) || executable.Contains('"') || executable.Contains('\0')
            || (arguments?.Contains('\0') ?? false) || !IsDriveExe(executable))
        {
            return Task.FromResult(new UnelevatedStartResult(UnelevatedStartState.StartFailed, ErrorInvalidParameter));
        }

        return Task.Run(() => Start(executable, arguments ?? string.Empty), CancellationToken.None);
    }

    /// <summary>Defence in depth: only a drive-letter path to an .exe (no UNC, no \\?\, no .bat/.cmd that cmd.exe would interpret).</summary>
    private static bool IsDriveExe(string path) =>
        path.Length > 7 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private UnelevatedStartResult Start(string executable, string arguments)
    {
        ShellTokenResult acquired;
        try
        {
            acquired = _tokens.Acquire();
        }
        catch (Exception)
        {
            // Cannot even find out whose token it is: refuse, do not start.
            return new UnelevatedStartResult(UnelevatedStartState.NeedsUnelevated);
        }

        if (acquired.State != UnelevatedStartState.Started || acquired.Token is null)
        {
            acquired.Token?.Dispose();
            return acquired.State == UnelevatedStartState.StartFailed
                ? new UnelevatedStartResult(UnelevatedStartState.StartFailed, acquired.SystemError)
                : new UnelevatedStartResult(UnelevatedStartState.NeedsUnelevated);
        }

        using (acquired.Token)
        {
            var error = _starter.Start(acquired.Token, executable, arguments);
            return error is null
                ? new UnelevatedStartResult(UnelevatedStartState.Started)
                : new UnelevatedStartResult(UnelevatedStartState.StartFailed, error);
        }
    }
}
