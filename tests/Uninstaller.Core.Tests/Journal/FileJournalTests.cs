using System.Text;
using System.Text.Json;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Storage.StorageWorld;

namespace Uninstaller.Core.Tests.Journal;

/// <summary>F-005: format, append-only writes with flush, concurrency, tolerant reading.</summary>
public sealed class FileJournalTests
{
    private const string December = JournalDirectory + @"\2026-12.jsonl";

    private static readonly JournalEntry Quarantined = new(JournalActionKind.MovedToQuarantine, JournalResult.Ok)
    {
        OperationId = Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
        Program = new JournalProgram("Discord", "1.0.9", "Discord Inc."),
        Target = new JournalTarget(JournalTargetType.FileSystem, @"C:\Users\u\AppData\Roaming\discord"),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task FirstWrite_CreatesMonthFile_OneLineWithAllFields_AC1()
    {
        var world = new StorageWorld(At("2026-12-07T10:15:30.123Z"));
        var journal = world.CreateJournal();

        var result = await journal.WriteAsync(Quarantined, Ct);

        Assert.True(result.Succeeded);
        var text = Encoding.UTF8.GetString(world.Fs.ReadAllBytes(December));
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("2026-12-07T10:15:30.123Z", root.GetProperty("ts").GetString());
        Assert.Equal("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b", root.GetProperty("op").GetString());
        Assert.Equal("MovedToQuarantine", root.GetProperty("kind").GetString());
        Assert.Equal("Discord", root.GetProperty("program").GetProperty("name").GetString());
        Assert.Equal("1.0.9", root.GetProperty("program").GetProperty("version").GetString());
        Assert.Equal("Discord Inc.", root.GetProperty("program").GetProperty("publisher").GetString());
        Assert.Equal("FileSystem", root.GetProperty("target").GetProperty("type").GetString());
        Assert.Equal(@"C:\Users\u\AppData\Roaming\discord", root.GetProperty("target").GetProperty("path").GetString());
        Assert.Equal("Ok", root.GetProperty("result").GetString());
        Assert.False(root.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task MonthBoundary_UtcTime_TwoFiles_AC2()
    {
        var world = new StorageWorld(At("2026-12-31T23:59:59.999Z"));
        var journal = world.CreateJournal();

        await journal.WriteAsync(Quarantined, Ct);
        world.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await journal.WriteAsync(Quarantined, Ct);

        Assert.Single(Lines(world, December));
        Assert.Single(Lines(world, JournalDirectory + @"\2027-01.jsonl"));
    }

    [Fact]
    public async Task SpecialCharacters_OneLine_RoundTripExact_AC3()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();
        var path = "C:\\Пользователи\\a\"b\\c\nd\r\te\u0001";
        var entry = Quarantined with
        {
            Target = new JournalTarget(JournalTargetType.RegistryValue, path, "név\n", RegistryView.Registry32),
            Data = new Dictionary<string, string> { ["error"] = "x\ny" },
        };

        await journal.WriteAsync(entry, Ct);
        var read = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Single(Lines(world, December));
        Assert.Contains("Пользователи", Encoding.UTF8.GetString(world.Fs.ReadAllBytes(December)), StringComparison.Ordinal);
        var record = Assert.Single(read.Records);
        Assert.Equal(path, record.Entry.Target!.Path);
        Assert.Equal("név\n", record.Entry.Target.ValueName);
        Assert.Equal(RegistryView.Registry32, record.Entry.Target.View);
        Assert.Equal("x\ny", record.Entry.Data["error"]);
        Assert.Equal(entry.Program, record.Entry.Program);
        Assert.Equal(entry.OperationId, record.Entry.OperationId);
    }

    [Fact]
    public async Task UnpairedSurrogate_WrittenAsReplacementChar()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();

        var result = await journal.WriteAsync(Quarantined with { Program = new JournalProgram("a\uD800b") }, Ct);
        var read = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.True(result.Succeeded);
        Assert.Equal("a\uFFFDb", Assert.Single(read.Records).Entry.Program!.Name);
    }

    [Fact]
    public async Task AppendOnly_ExistingBytesUnchanged_AC4()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z")).WithPreparedRoot();
        var journal = world.CreateJournal();
        for (var i = 0; i < 3; i++)
        {
            await journal.WriteAsync(Quarantined, Ct);
        }

        var before = world.Fs.ReadAllBytes(December);
        await journal.WriteAsync(Quarantined with { Kind = JournalActionKind.Restored }, Ct);
        var after = world.Fs.ReadAllBytes(December);

        Assert.Equal(before, after.AsSpan(0, before.Length).ToArray());
        Assert.Equal(4, Lines(world, December).Length);
        Assert.Contains("\"Restored\"", Lines(world, December)[3], StringComparison.Ordinal);
        Assert.DoesNotContain(world.Mutations.All, m => m.Target == December && m.Kind is not (MutationKind.AppendLine or MutationKind.FlushToDisk));
    }

    [Fact]
    public async Task FlushedBeforeSuccess_AC5()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z")).WithPreparedRoot();
        var journal = world.CreateJournal();

        var result = await journal.WriteAsync(Quarantined, Ct);

        // The fake records FlushToDisk inside AppendLine, i.e. before WriteAsync could report success.
        Assert.True(result.Succeeded);
        var last = world.Mutations.All.TakeLast(2).Select(m => (m.Kind, m.Target)).ToList();
        Assert.Equal([(MutationKind.AppendLine, December), (MutationKind.FlushToDisk, December)], last);
    }

    [Fact]
    public async Task EightThreads_500Each_NoBrokenLines_AC6()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(
            async () =>
            {
                for (var i = 0; i < 500; i++)
                {
                    var result = await journal.WriteAsync(
                        Quarantined with { Data = new Dictionary<string, string> { ["thread"] = $"{t}", ["i"] = $"{i}" } }, Ct);
                    Assert.True(result.Succeeded);
                }
            },
            Ct)));
        var read = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Equal(4000, read.Records.Count);
        Assert.Equal(0, read.SkippedLines);
        Assert.Equal(4000, read.Records.Select(r => r.Entry.Data["thread"] + "/" + r.Entry.Data["i"]).Distinct().Count());
    }

    [Fact]
    public async Task TruncatedLastLine_SkippedAndCounted_NextWriteStartsNewLine_AC7()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var good = JournalLineCodec.Encode(At("2026-12-06T10:00:00Z"), Quarantined);
        world.Fs.AddFile(December, good + "\n" + good + "\n" + good[..20]).AddFile(StorageWorld.Marker);
        var journal = world.CreateJournal();

        var first = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);
        await journal.WriteAsync(Quarantined with { Kind = JournalActionKind.Restored }, Ct);
        var second = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Equal(2, first.Records.Count);
        Assert.Equal(1, first.SkippedLines);
        Assert.NotEmpty(world.JournalLog.Warnings);
        Assert.Equal(3, second.Records.Count);
        Assert.Equal(JournalActionKind.Restored, second.Records[^1].Entry.Kind);
        Assert.Equal(1, second.SkippedLines);
    }

    [Fact]
    public async Task UnknownKindAndExtraField_KeptAsUnknownWithCode_AC8()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(December, """{"v":1,"ts":"2026-12-07T10:15:30.123Z","kind":"FutureKind","extra":{"a":1},"program":{"name":"X"},"target":{"type":"Galaxy","path":"C:\\x"},"result":"Ok"}""" + "\n");

        var read = await world.CreateJournal().ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        var record = Assert.Single(read.Records);
        Assert.Equal(JournalActionKind.Unknown, record.Entry.Kind);
        Assert.Equal("FutureKind", record.KindCode);
        Assert.Equal("X", record.Entry.Program!.Name);
        Assert.Equal(JournalTargetType.Unknown, record.Entry.Target!.Type);
        Assert.Equal(@"C:\x", record.Entry.Target.Path);
        Assert.Equal(JournalResult.Ok, record.Entry.Result);
        Assert.Equal(At("2026-12-07T10:15:30.123Z"), record.TimestampUtc);
    }

    [Theory]
    [InlineData("""{"v":2,"ts":"2026-12-07T10:00:00.000Z","kind":"Removed","result":"Ok"}""")]
    [InlineData("""{"ts":"2026-12-07T10:00:00.000Z","kind":"Removed","result":"Ok"}""")]
    [InlineData("""{"v":1,"kind":"Removed","result":"Ok"}""")]
    [InlineData("""{"v":1,"ts":"2026-12-07T10:00:00.000Z","result":"Ok"}""")]
    [InlineData("[1]")]
    public async Task UnsupportedOrIncompleteLine_Skipped_AC9(string line)
    {
        var world = new StorageWorld();
        world.Fs.AddFile(December, line + "\n\n   \n");

        var read = await world.CreateJournal().ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Empty(read.Records);
        Assert.Equal(1, read.SkippedLines);
    }

    /// <summary>P-71: the startup manager is gone, its records in the journals of earlier versions stay readable.</summary>
    [Theory]
    [InlineData("StartupDisabled", JournalActionKind.StartupDisabled)]
    [InlineData("StartupEnabled", JournalActionKind.StartupEnabled)]
    [InlineData("StartupQuarantined", JournalActionKind.StartupQuarantined)]
    [InlineData("StartupRefused", JournalActionKind.StartupRefused)]
    public async Task StartupManagerRecordOfEarlierVersion_StillRead(string code, JournalActionKind expected)
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();
        await journal.WriteAsync(Quarantined, Ct);
        var line = Encoding.UTF8.GetString(world.Fs.ReadAllBytes(December)).Replace("MovedToQuarantine", code, StringComparison.Ordinal);
        world.Fs.WriteAllBytesAtomic(December, Encoding.UTF8.GetBytes(line));

        var read = await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Equal(expected, Assert.Single(read.Records).Entry.Kind);
    }

    [Fact]
    public async Task InvalidUtf8_SpoilsOneLineOnly()
    {
        var world = new StorageWorld();
        var good = Encoding.UTF8.GetBytes(JournalLineCodec.Encode(At("2026-12-06T10:00:00Z"), Quarantined) + "\n");
        world.Fs.AddFile(December, [.. good, (byte)'{', 0xC3, 0x28, (byte)'\n', .. good]);

        var read = await world.CreateJournal().ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Equal(2, read.Records.Count);
        Assert.Equal(1, read.SkippedLines);
    }

    [Fact]
    public async Task DiskFull_ErrorReturnedAndLogged_FileIntact_AC10()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();
        await journal.WriteAsync(Quarantined, Ct);
        var before = world.Fs.ReadAllBytes(December);
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, December, IoErrorKind.Other);

        var result = await journal.WriteAsync(Quarantined, Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(IoErrorKind.Other, result.Error);
        Assert.NotEmpty(world.JournalLog.Errors);
        Assert.Equal(before, world.Fs.ReadAllBytes(December));
    }

    [Fact]
    public async Task PeriodAcrossMonths_OnlyInterval_Chronological_AC12()
    {
        var world = new StorageWorld();
        string Line(string ts) => JournalLineCodec.Encode(At(ts), Quarantined) + "\n";
        world.Fs.AddFile(JournalDirectory + @"\2026-11.jsonl", Line("2026-11-10T00:00:00Z") + Line("2026-11-15T00:00:00Z") + Line("2026-11-20T00:00:00Z"));
        world.Fs.AddFile(December, Line("2026-12-01T00:00:00Z") + Line("2026-12-05T00:00:00Z") + Line("2026-12-06T00:00:00Z"));

        var read = await world.CreateJournal().ReadAsync(At("2026-11-15T00:00:00Z"), At("2026-12-05T00:00:00Z"), Ct);

        Assert.Equal(
            [At("2026-11-15T00:00:00Z"), At("2026-11-20T00:00:00Z"), At("2026-12-01T00:00:00Z"), At("2026-12-05T00:00:00Z")],
            read.Records.Select(r => r.TimestampUtc));
        Assert.Equal(0, read.SkippedLines);
    }

    [Fact]
    public async Task Read_WholeRange_MinToMax_OnlyExistingMonthFiles_NoProbing_R1_2()
    {
        var world = new StorageWorld();
        string Line(string ts) => JournalLineCodec.Encode(At(ts), Quarantined) + "\n";
        world.Fs.AddFile(JournalDirectory + @"\2027-01.jsonl", Line("2027-01-02T00:00:00Z"));
        world.Fs.AddFile(December, Line("2026-12-01T00:00:00Z"));
        world.Fs.AddFile(JournalDirectory + @"\notes.txt", "x").AddFile(JournalDirectory + @"\2026-13.jsonl", Line("2026-12-02T00:00:00Z"));

        var read = await world.CreateJournal().ReadAsync(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Ct);

        Assert.Equal([At("2026-12-01T00:00:00Z"), At("2027-01-02T00:00:00Z")], read.Records.Select(r => r.TimestampUtc));
        Assert.Equal(2, world.Fs.CallCount(FakeFileSystemOperation.ReadAllBytes));
    }

    public static TheoryData<JournalEntry> MalformedEntries => new()
    {
        new JournalEntry((JournalActionKind)99, JournalResult.Ok),
        new JournalEntry(JournalActionKind.Removed, (JournalResult)99),
        Quarantined with { Program = new JournalProgram(null!) },
        Quarantined with { Target = new JournalTarget(JournalTargetType.FileSystem, null!) },
        Quarantined with { Target = new JournalTarget((JournalTargetType)99, @"C:\x") },
        Quarantined with { Target = new JournalTarget(JournalTargetType.RegistryKey, @"HKLM\X", View: (RegistryView)99) },
        Quarantined with { Data = new Dictionary<string, string> { ["k"] = null! } },
    };

    [Theory]
    [MemberData(nameof(MalformedEntries))]
    public void MalformedEntry_RejectedSynchronously_NothingWritten_R1_4(JournalEntry entry)
    {
        var world = new StorageWorld();

        Assert.ThrowsAny<ArgumentException>(() => { _ = world.CreateJournal().WriteAsync(entry, Ct); });

        Assert.True(world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task Read_ChangesNothing_MissingFilesAndDirectory_Empty()
    {
        var world = new StorageWorld();

        var read = await world.CreateJournal().ReadAsync(At("2026-01-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Empty(read.Records);
        Assert.True(world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task Read_JournalDirectoryIsJunction_Empty()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(@"C:\Elsewhere\2026-12.jsonl", JournalLineCodec.Encode(At("2026-12-06T00:00:00Z"), Quarantined) + "\n");
        world.Fs.AddDirectory(Root).AddJunction(JournalDirectory, @"C:\Elsewhere");

        var read = await world.CreateJournal().ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct);

        Assert.Empty(read.Records);
    }

    [Fact]
    public async Task UninstallerExitCode_InData_AC14()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        var journal = world.CreateJournal();

        await journal.WriteAsync(
            new JournalEntry(JournalActionKind.UninstallerFinished, JournalResult.Ok) { Data = new Dictionary<string, string> { ["exitCode"] = "1641" } },
            Ct);
        var record = Assert.Single((await journal.ReadAsync(At("2026-12-01T00:00:00Z"), At("2026-12-31T00:00:00Z"), Ct)).Records);

        Assert.Equal(JournalActionKind.UninstallerFinished, record.Entry.Kind);
        Assert.Equal("1641", record.Entry.Data["exitCode"]);
        Assert.Null(record.Entry.Program);
    }

    [Fact]
    public async Task DataDirectoryIsLink_WriteFails_NothingWrittenThroughLink_AC15()
    {
        var world = new StorageWorld(At("2026-12-07T10:00:00Z"));
        world.Fs.AddDirectory(@"C:\Windows\System32").AddJunction(Root, @"C:\Windows\System32");

        var result = await world.CreateJournal().WriteAsync(Quarantined, Ct);

        Assert.False(result.Succeeded);
        Assert.True(world.Mutations.IsEmpty);
        Assert.NotEmpty(world.JournalLog.Errors);
        Assert.False(world.Fs.Exists(@"C:\Windows\System32\journal"));
    }

    [Fact]
    public async Task CancelledBeforeStart_NothingWritten()
    {
        var world = new StorageWorld();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.CreateJournal().WriteAsync(Quarantined, cts.Token));

        Assert.True(world.Mutations.IsEmpty);
    }

    private static string[] Lines(StorageWorld world, string path) =>
        Encoding.UTF8.GetString(world.Fs.ReadAllBytes(path)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
