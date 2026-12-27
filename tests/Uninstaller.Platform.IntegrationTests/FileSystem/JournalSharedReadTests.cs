using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Storage;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Platform.IntegrationTests.FileSystem;

/// <summary>F-005 AC-13 / FR-10: a journal file held open for appending (as AppendLine opens it: share read) is readable by
/// another reader. Real file in the S-17 sandbox; the data directory is placed in the sandbox through a fake ProgramData.</summary>
public sealed class JournalSharedReadTests : SandboxTestBase
{
    [Fact]
    public async Task FileOpenForAppend_ReadSucceeds()
    {
        var root = Path.Combine(Sandbox.Directory, "Uninstaller");
        var journalFile = Path.Combine(root, "journal", "2026-12.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(journalFile)!);
        var line = JournalLineCodec.Encode(
            new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
            new JournalEntry(JournalActionKind.Restored, JournalResult.Ok));
        await File.WriteAllTextAsync(journalFile, line + "\n", TestContext.Current.CancellationToken);
        var environment = new FakeSystemEnvironment().SetKnownFolder(KnownFolder.ProgramData, Sandbox.Directory);
        var data = new DataDirectory(Sandbox.FileSystem, environment, TestClock.Create(), NullLogger<DataDirectory>.Instance);
        using var journal = new FileJournal(Sandbox.FileSystem, data, TestClock.Create(), NullLogger<FileJournal>.Instance);

        JournalReadResult read;
        await using (new FileStream(journalFile, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            read = await journal.ReadAsync(
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(JournalActionKind.Restored, Assert.Single(read.Records).Entry.Kind);
        Assert.Empty(read.UnreadableFiles);
    }
}
