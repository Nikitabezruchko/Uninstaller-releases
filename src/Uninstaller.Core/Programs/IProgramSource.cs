namespace Uninstaller.Core.Programs;

public sealed record SourceStatus(SourceState State, string? Reason);

public sealed record SourceReadResult(IReadOnlyList<ProgramRecord> Records, SourceStatus Status);

/// <summary>A producer of program records (registry, Store, launchers). Registered in DI; the catalog knows none of them.</summary>
public interface IProgramSource
{
    string Id { get; }

    /// <summary>Any exception except <see cref="OperationCanceledException"/> marks the source as failed; the catalog survives.</summary>
    Task<SourceReadResult> ReadAsync(CancellationToken ct);
}
