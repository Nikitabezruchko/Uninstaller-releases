using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Storage.StorageWorld;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: cross-package scenarios (settings, journal, data directory, guard) on fakes only (S-17).</summary>
public sealed class QaM1IntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SafetyGuard CreateGuard(StorageWorld world, ISettingsStore settings) =>
        new(new PathNormalizer(world.System.Environment, world.Fs), world.System.Environment, world.Fs, world.System.Registry, settings, [],
            new ListLogger<SafetyGuard>());

    /// <summary>A hand-edited settings.json pointing the quarantine to a system folder is loaded, but the guard refuses it (S-03).</summary>
    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\Q")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\ProgramData\Uninstaller")]
    public async Task SettingsWithSystemQuarantineFolder_LoadedButGuardRejects(string jsonPath)
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile($$"""{"quarantineFolder":"{{jsonPath}}"}""");
        var store = world.CreateSettingsStore();

        var settings = await store.LoadAsync(Ct);

        // The store itself refuses the system folder (default is used); whatever is kept as "previous" is refused by the guard.
        Assert.Equal(@"C:\$UninstallerQuarantine", settings.QuarantineFolder);
        var guard = CreateGuard(world, store);
        Assert.True(guard.ValidateQuarantineFolder(settings.QuarantineFolder).IsAllowed);
        foreach (var previous in settings.PreviousQuarantineFolders)
        {
            Assert.False(guard.ValidateQuarantineFolder(previous).IsAllowed, previous);
        }
    }

    [Fact]
    public async Task SettingsWithGarbageQuarantineFolder_FallsBackToDefault_WhichGuardAccepts()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"quarantineFolder":"not a path|<>"}""");
        var store = world.CreateSettingsStore();

        var settings = await store.LoadAsync(Ct);

        Assert.Equal(@"C:\$UninstallerQuarantine", settings.QuarantineFolder);
        Assert.True(CreateGuard(world, store).ValidateQuarantineFolder(settings.QuarantineFolder).IsAllowed);
    }

    /// <summary>The app's own data (settings and journal) is protected from findings (S-03).</summary>
    [Theory]
    [InlineData(SettingsPath)]
    [InlineData(JournalDirectory + @"\2026-12.jsonl")]
    [InlineData(Root)]
    public void GuardRejectsOwnSettingsAndJournalFiles(string path)
    {
        var world = new StorageWorld().WithPreparedRoot();
        var store = world.CreateSettingsStore();
        var guard = CreateGuard(world, store);
        var normalized = new PathNormalizer(world.System.Environment, world.Fs).Normalize(path, PathInputKind.Literal);
        Assert.True(normalized.IsSuccess);

        var verdict = guard.Evaluate(new FileSystemTarget(normalized.Value, IsDirectory: false), new SafetyContext());

        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S03, verdict.Rule);
    }

    /// <summary>One data directory serves both stores; a hostile one is moved aside once and both then work in the new one.</summary>
    [Fact]
    public async Task HostileDataDirectory_SettingsAndJournalBothUseTheFreshOne_PlantedFilesNeverRead()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root).SetOwner(Root, ForeignSid);
        world.Fs.AddFile(SettingsPath, """{"quarantineFolder":"C:\Windows"}""");
        var settings = world.CreateSettingsStore();
        var journal = world.CreateJournal();

        var loaded = await settings.LoadAsync(Ct);
        var saved = await settings.SaveAsync(loaded with { AutoRefresh = false }, Ct);
        var written = await journal.WriteAsync(new JournalEntry(JournalActionKind.MovedToQuarantine, JournalResult.Ok), Ct);

        Assert.Equal(@"C:\$UninstallerQuarantine", loaded.QuarantineFolder);
        Assert.Equal(SettingsSaveResult.Saved, saved);
        Assert.True(written.Succeeded);
        Assert.Equal(1, world.Mutations.All.Count(m => m.Kind == MutationKind.Move));
    }

    /// <summary>Unicode and very long program names survive a journal round trip.</summary>
    [Fact]
    public async Task Journal_UnicodeAndLongNames_RoundTrip()
    {
        var world = new StorageWorld(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero)).WithPreparedRoot();
        var journal = world.CreateJournal();
        var name = "Программа \u4e2d\u6587 \ud83d\ude00 " + new string('x', 5000);
        var path = @"C:\Users\u\AppData\Roaming\" + new string('д', 240);
        var entry = new JournalEntry(JournalActionKind.MovedToQuarantine, JournalResult.Ok)
        {
            Program = new JournalProgram(name, "1", "p"),
            Target = new JournalTarget(JournalTargetType.FileSystem, path),
        };

        Assert.True((await journal.WriteAsync(entry, Ct)).Succeeded);
        var read = await journal.ReadAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Ct);

        var item = Assert.Single(read.Records);
        Assert.Equal(name, item.Entry.Program!.Name);
        Assert.Equal(path, item.Entry.Target!.Path);
    }
}
