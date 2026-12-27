using System.Diagnostics;
using System.Security.Principal;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Instance;

public enum SessionAccountMatch
{
    Unknown,
    Same,
    Different,
}

public static class SessionAccount
{
    public static Task<SessionAccountMatch> CheckAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Compare(CurrentProcessAccount, WtsApi32.Read,
            account => (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))), cancellationToken);

    private static (SecurityIdentifier? Sid, int Session) CurrentProcessAccount()
    {
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        return (identity.User, process.SessionId);
    }

    internal static SessionAccountMatch Compare(Func<(SecurityIdentifier? Sid, int Session)> current,
        Func<int, WtsApi32.InfoClass, string?> read, Func<NTAccount, SecurityIdentifier> resolve)
    {
        try
        {
            // The console session can belong to somebody else when running over Remote Desktop.
            var (processSid, sessionId) = current();
            var user = read(sessionId, WtsApi32.InfoClass.UserName);
            var domain = read(sessionId, WtsApi32.InfoClass.DomainName);
            if (processSid is null || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(domain))
            {
                return SessionAccountMatch.Unknown;
            }

            var owner = resolve(new NTAccount(domain, user));
            return processSid.Equals(owner) ? SessionAccountMatch.Same : SessionAccountMatch.Different;
        }
        catch (Exception)
        {
            // Access denied or account lookup unavailable: do not infer a different user.
            return SessionAccountMatch.Unknown;
        }
    }
}
