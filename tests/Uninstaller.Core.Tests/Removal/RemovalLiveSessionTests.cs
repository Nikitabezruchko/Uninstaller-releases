using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Removal;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-043 (P-46 R1-6): finishing a removal ends the "running" state of its records, also when the journal refuses the last entry.</summary>
public sealed class RemovalLiveSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishAsync_EndsTheSession_EvenWhenTheJournalRefuses(bool journalFails)
    {
        var f = new RemovalFixture();
        var store = f.World.CreateStore();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(
            JournalWriteResult.Success, journalFails ? new JournalWriteResult(IoErrorKind.AccessDenied) : JournalWriteResult.Success);
        var audit = new RemovalJournal(journal, store);

        var session = await audit.StartAsync(f.Targets.Primary);
        Assert.NotNull(session);
        Assert.True(store.IsOperationLive(session.OperationId));

        await audit.FinishAsync([], cancelled: false, failure: null);

        Assert.False(store.IsOperationLive(session.OperationId));
        using var byUser = store.TryBeginPurge(session.OperationId, byUser: true);
        Assert.NotNull(byUser); // the user may purge it at once; the age and limit runs may not (QuarantineOwnRunPurgeTests)
    }
}
