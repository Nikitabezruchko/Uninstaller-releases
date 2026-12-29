namespace Uninstaller.Core.Programs;

/// <summary>Data patch for one program (MSI details, folder size…). Applied to the merged data by id; unknown ids are ignored.
/// <see cref="Apply"/> must be pure and cheap: the catalog calls it on every publication (ADR-011).</summary>
public sealed record ProgramPatch(ProgramId Id, Func<ProgramData, ProgramData> Apply);

/// <summary>Where an enricher hands over its patches (ADR-011 p.2). Thread-safe.</summary>
public interface IPatchSink
{
    /// <summary>Adds or replaces (by <see cref="ProgramPatch.Id"/>) the patches of this enricher and publishes a new snapshot at once.
    /// "No patch for a program" means "nothing"; an identity patch replaces an earlier one.</summary>
    void Submit(IReadOnlyCollection<ProgramPatch> patches);

    /// <summary>Null = the whole catalog (a full run). Not null = a partial run (ADR-013): ids of the programs of the refreshed sources;
    /// an enricher must only look at those programs (patches of the others stay as they are).</summary>
    IReadOnlySet<string>? Scope => null;
}

/// <summary>
/// Adds data to programs after the sources are merged. Enrichers run one after another in registration order; each one gets the
/// snapshot that already contains the patches of the previous ones (ADR-011 p.3). Cancellation: throw OperationCanceledException.
/// </summary>
public interface IProgramEnricher
{
    string Id { get; }

    /// <summary>May supply an install path or other ownership data. Run before background-only enrichers.</summary>
    bool AffectsOwnership => false;

    Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct);
}

/// <summary>An enricher that keeps results between runs.</summary>
internal interface IResettableEnricher
{
    void Reset();
}
