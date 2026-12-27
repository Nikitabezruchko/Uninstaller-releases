using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Processes;

/// <summary>What is known about a token: is it elevated, whose it is, which session.</summary>
internal readonly record struct TokenFacts(bool Elevated, string UserSid, int SessionId, int? IntegrityRid = null);

/// <summary>P-60 (F-068 FR-8): the shell's token may be used for a de-elevated start only if it is NOT elevated and belongs to the
/// same user and the same session as this process. Anything else is a refusal (fail-closed).</summary>
internal static class UnelevatedTokenPolicy
{
    /// <summary>SECURITY_MANDATORY_HIGH_RID.</summary>
    public const int HighIntegrityRid = 0x3000;

    public static bool IsAcceptable(TokenFacts shell, TokenFacts own) =>
        !shell.Elevated
        && shell.IntegrityRid is { } rid && rid < HighIntegrityRid   // unreadable level = refusal; High/System never accepted
        && shell.UserSid.Length > 0
        && string.Equals(shell.UserSid, own.UserSid, StringComparison.OrdinalIgnoreCase)
        && shell.SessionId == own.SessionId;
}

/// <summary>Result of looking for a de-elevated token. <see cref="Token"/> is set only with <see cref="UnelevatedStartState.Started"/>
/// (meaning "token ready"); the caller disposes it.</summary>
internal sealed record ShellTokenResult(SafeFileHandle? Token, UnelevatedStartState State, int? SystemError = null);

internal interface IShellTokenSource
{
    ShellTokenResult Acquire();
}

/// <summary>Takes the token of the shell process (explorer.exe: the owner of the desktop window) and duplicates it as a primary token.</summary>
internal sealed unsafe class WindowsShellTokenSource : IShellTokenSource
{
    public ShellTokenResult Acquire()
    {
        var shell = UnelevatedNative.GetShellWindow();
        if (shell == 0 || UnelevatedNative.GetWindowThreadProcessId(shell, out var pid) == 0 || pid == 0)
        {
            return Refuse();
        }

        using var process = UnelevatedNative.OpenProcess(UnelevatedNative.ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid
            || !UnelevatedNative.OpenProcessToken(process, UnelevatedNative.TokenDuplicate | UnelevatedNative.TokenQuery, out var token))
        {
            return Refuse();
        }

        try
        {
            var facts = ReadFacts(token);
            if (facts is null || !UnelevatedTokenPolicy.IsAcceptable(facts.Value, OwnFacts()))
            {
                return Refuse();
            }

            if (!UnelevatedNative.DuplicateTokenEx(token, UnelevatedNative.DuplicateAccess, 0, UnelevatedNative.SecurityImpersonation,
                    UnelevatedNative.TokenPrimary, out var primary))
            {
                return new ShellTokenResult(null, UnelevatedStartState.StartFailed, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            }

            return new ShellTokenResult(primary, UnelevatedStartState.Started);
        }
        finally
        {
            token.Dispose();
        }
    }

    private static ShellTokenResult Refuse() => new(null, UnelevatedStartState.NeedsUnelevated);

    private static TokenFacts OwnFacts()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new TokenFacts(false, identity.User?.Value ?? string.Empty, SessionOfCurrentProcess());
    }

    private static int SessionOfCurrentProcess() =>
        UnelevatedNative.ProcessIdToSessionId((uint)System.Environment.ProcessId, out var session) ? (int)session : -1;

    private static TokenFacts? ReadFacts(SafeFileHandle token)
    {
        uint elevation = 0, session = 0;
        if (!UnelevatedNative.GetTokenInformation(token, UnelevatedNative.TokenElevation, (byte*)&elevation, sizeof(uint), out _)
            || !UnelevatedNative.GetTokenInformation(token, UnelevatedNative.TokenSessionId, (byte*)&session, sizeof(uint), out _))
        {
            return null;
        }

        var buffer = stackalloc byte[256];
        if (!UnelevatedNative.GetTokenInformation(token, UnelevatedNative.TokenUser, buffer, 256, out _))
        {
            return null;
        }

        var sid = *(nint*)buffer;
        if (sid == 0)
        {
            return null;
        }

        var userSid = new SecurityIdentifier(sid).Value;
        var label = stackalloc byte[64];
        int? rid = null;
        if (UnelevatedNative.GetTokenInformation(token, UnelevatedNative.TokenIntegrityLevel, label, 64, out _) && *(nint*)label != 0)
        {
            // TOKEN_MANDATORY_LABEL -> SID; the integrity level is the last sub-authority (SID header is 8 bytes).
            var labelSid = (byte*)*(nint*)label;
            var count = labelSid[1];
            if (count > 0)
            {
                rid = (int)*(uint*)(labelSid + 8 + 4 * (count - 1));
            }
        }

        return new TokenFacts(elevation != 0, userSid, (int)session, rid);
    }
}
