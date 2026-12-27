using Microsoft.Extensions.Logging;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Journal;

/// <summary>S-18: a write that never throws, so a broken journal cannot break the action it describes.</summary>
internal static class JournalWriting
{
    /// <summary>False when the entry is not in the journal (an error or an exception, both logged): the caller decides whether the action
    /// may start without it. Never cancelled: what was done must be recorded.</summary>
    internal static async Task<bool> TryWriteAsync(this IJournal journal, JournalEntry entry, ILogger log)
    {
        try
        {
            var write = await journal.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
            if (write.Succeeded)
            {
                return true;
            }

            log.LogError("Cannot journal {Action}: {Error}", entry.Kind, write.Error);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Cannot journal {Action}", entry.Kind);
        }

        return false;
    }

    internal static JournalProgram ForJournal(this InstalledProgram program) =>
        new(program.DisplayName, program.Data.Version, program.Data.Publisher);
}
