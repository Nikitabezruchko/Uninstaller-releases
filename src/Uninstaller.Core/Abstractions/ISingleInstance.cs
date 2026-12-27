namespace Uninstaller.Core.Abstractions;

/// <summary>Outcome of <see cref="ISingleInstance.Acquire"/> (F-086 FR-15..FR-17).</summary>
public enum SingleInstanceState
{
    /// <summary>This process is the only instance and keeps the machine-wide mark until disposed.</summary>
    First,

    /// <summary>Another instance of the same Windows session exists; it was asked to come to the foreground.</summary>
    ActivatedExisting,

    /// <summary>An instance exists in another Windows session (another user).</summary>
    RunningInOtherSession,
}

/// <summary>
/// The "one instance per machine" mark (F-086 FR-15). Acquire creates nothing in the application data and writes no journal,
/// quarantine or settings, so a second process can decide before any of them is touched.
/// </summary>
public interface ISingleInstance : IDisposable
{
    /// <summary>Synchronous, about one second at most.</summary>
    SingleInstanceState Acquire();

    /// <summary>A later instance of the same session asks this one to come to the foreground. Raised on a background thread.</summary>
    event EventHandler? ActivationRequested;

    /// <summary>F-078 FR-3: passes a path to the first instance. Only after <see cref="SingleInstanceState.ActivatedExisting"/>;
    /// false — not delivered. Synchronous, about ten seconds at most.</summary>
    bool TrySendOpenRequest(string path);

    /// <summary>The handler of paths sent by later instances (first instance only). A path received before this call is delivered
    /// at once; the last one wins. Called on a background thread.</summary>
    void ReceiveOpenRequests(Action<string> handler);
}
