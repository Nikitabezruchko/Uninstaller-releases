using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Removal;

internal static class RestoreJournal
{
    internal static async Task<bool> WriteAsync(IJournal journal, ILogger logger, Guid operation,
        QuarantineProgram? program, QuarantineItem? item, RestoreItemResult result)
    {
        var outcome = result.Outcome;
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["status"] = outcome.Status.ToString(),
            ["number"] = result.Id.Number.ToString(CultureInfo.InvariantCulture),
            ["manifest"] = result.Id.ManifestPath,
        };
        if (outcome.ActualPath is { } path)
        {
            data["actualPath"] = path;
        }

        if (outcome.Reason is { } reason)
        {
            data["reason"] = reason;
        }

        if (outcome.Rule is { } rule)
        {
            data["rule"] = rule.ToCode();
        }

        var status = outcome.Status switch
        {
            RestoreStatus.Restored or RestoreStatus.Renamed => JournalResult.Ok,
            RestoreStatus.Failed or RestoreStatus.Partial or RestoreStatus.Corrupt or RestoreStatus.Missing => JournalResult.Error,
            _ => JournalResult.Skipped,
        };
        var entry = new JournalEntry(JournalActionKind.Restored, status)
        {
            OperationId = operation,
            Program = program is null ? null : new(program.Name, program.Version, program.Publisher),
            Target = item is null ? null : new(QuarantineStore.TargetType(item.Kind), item.Source, item.ValueName),
            Data = data,
        };
        try
        {
            var written = await journal.WriteAsync(entry);
            if (written.Succeeded)
            {
                return true;
            }

            logger.LogError("Restore audit failed for {Id}: {Error}", result.Id, written.Error);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Restore audit failed for {Id}", result.Id);
        }

        return false;
    }
}
