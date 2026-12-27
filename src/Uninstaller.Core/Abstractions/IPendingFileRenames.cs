namespace Uninstaller.Core.Abstractions;

/// <summary>
/// F-053 / ADR-014: the single point that asks Windows for a delayed rename at the next boot. The queue is read elsewhere
/// (PendingRenameQueue, through IRegistry, read-only). The only caller of <see cref="Schedule"/> is PendingRebootQuarantine.
/// </summary>
public interface IPendingFileRenames
{
    /// <summary>One request "rename source into slot at next boot". No replace, no delete form, no cross-volume copy.
    /// Failure = <see cref="SystemIoException"/> (ADR-009 p.1). Never retried by the callee. A caller must re-read the queue afterwards
    /// (a failure code is not proof of absence).</summary>
    /// <exception cref="ArgumentException">source or slot is null or empty.</exception>
    void Schedule(string source, string slot);

    /// <summary>UTC moment of the current OS boot (for "this boot is later than the recorded one").</summary>
    /// <exception cref="SystemIoException">Other — cannot tell.</exception>
    DateTimeOffset GetBootTimeUtc();
}
