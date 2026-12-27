using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-028 FR-3: a pluggable source of candidates of one remnant type. It only PROPOSES (S-01, S-02): the guard decides. Read-only;
/// called once per scan with all targets. Adding a provider = a class + a DI registration; the pipeline does not change.
/// </summary>
public interface IFindingProvider
{
    string Id { get; }

    /// <summary>Remnant types of the provider — reported as "not checked" when it fails (FR-12).</summary>
    IReadOnlyList<FindingGroup> Groups { get; }

    Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct);
}
