using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Store;

/// <summary>F-019: Microsoft Store packages of the current user as programs. Read-only. A platform failure propagates: the catalog marks the source Failed (FR-10).</summary>
public sealed class StoreProgramSource(IPackageManager packages, TimeProvider time, ILogger<StoreProgramSource> log) : IProgramSource
{
    public const string SourceId = "store";

    public string Id => SourceId;

    public async Task<SourceReadResult> ReadAsync(CancellationToken ct)
    {
        var entries = await packages.GetInstalledPackagesAsync(ct).ConfigureAwait(false);
        var records = StorePackageSelector.Select(entries, time.LocalTimeZone, log);
        return new SourceReadResult(records, new SourceStatus(SourceState.Loaded, null));
    }
}
