using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Programs.Registry;

/// <summary>Adapter of <see cref="RegistryUninstallReader"/> to the catalog (F-016 → F-017).</summary>
public sealed class RegistryProgramSource(RegistryUninstallReader reader) : IProgramSource
{
    public const string SourceId = "registry";

    public string Id => SourceId;

    public async Task<SourceReadResult> ReadAsync(CancellationToken ct)
    {
        var result = await reader.ReadAsync(ct).ConfigureAwait(false);
        var records = new List<ProgramRecord>(result.Entries.Length);
        foreach (var entry in result.Entries)
        {
            // F-090 FR-9: the application never lists itself.
            if (InstallerIdentity.IsOwnEntry(entry.Origin.Hive, entry.Origin.View, entry.Origin.KeyName))
            {
                continue;
            }

            var data = entry.Data;
            string? mergeKey = null;
            if (MsiProductCodeRecognizer.Recognize(entry.Origin.KeyName, data) is { } code)
            {
                data = data with { ProductCode = code, InstallerType = InstallerType.Msi };
                mergeKey = "msi:" + code;
            }

            records.Add(new ProgramRecord(ProgramIds.Registry(entry.Origin), SourceId, mergeKey, PriorityOf(entry.Origin), data, [entry.Origin.PhysicalPath]));
        }

        var incomplete = result.Views.Where(v => v.State == ViewState.Incomplete).ToList();
        var status = incomplete.Count == 0
            ? new SourceStatus(SourceState.Loaded, null)
            : new SourceStatus(SourceState.Partial, string.Join("; ", incomplete.Select(v => $"{v.Hive}[{v.View}]: {v.Reason}")));
        return new SourceReadResult(records, status);
    }

    /// <summary>HKLM 64 → HKLM 32 → HKCU (F-017 FR-3).</summary>
    private static int PriorityOf(UninstallKeyOrigin origin) =>
        origin.Hive == RegistryHive.CurrentUser ? 2 : origin.View == RegistryView.Registry64 ? 0 : 1;
}
