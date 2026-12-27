using Uninstaller.Platform.Instance;

namespace Uninstaller.App.Startup;

/// <summary>One result of <see cref="SessionAccount.CheckAsync"/> per process: the F-089 warning, the Explorer menu keys and the
/// settings form. The check starts on the first access.</summary>
public sealed class SessionAccountState(Func<CancellationToken, Task<SessionAccountMatch>> check)
{
    private readonly Lazy<Task<SessionAccountMatch>> _match = new(() => check(CancellationToken.None));

    public Task<SessionAccountMatch> Match => _match.Value;

    /// <summary>False while the check runs, for another administrator and when the account is unknown: HKCU is then not written.</summary>
    public bool IsSameAccount => Match is { IsCompletedSuccessfully: true, Result: SessionAccountMatch.Same };
}
