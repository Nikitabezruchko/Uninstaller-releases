using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Reports;
using Uninstaller.Core.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Reports;

public sealed class ReportPackageTests
{
    private const string User = "Евгений";
    private const string Profile = @"C:\Users\" + User;

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static PersonalDataMasker Masker(FakeSystem system) => new(ReportIdentity.From(system.Environment, system.FileSystem));

    private static FakeSystem System()
    {
        var system = FakeSystem.CreateDefault(User);
        system.Environment.SetVariable("USERNAME", User).SetVariable("COMPUTERNAME", "PC1");
        system.FileSystem.AddDirectory(Profile).AddDirectory(@"C:\Users\Olga");
        return system;
    }

    private static Dictionary<string, string> Unpack(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.Name, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

    [Fact]
    public async Task F094_AC3_NoNameSurvivesInLogsJournalDetailsOrDescription()
    {
        var system = System();
        var time = TestClock.Create();
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime).ToString("yyyyMMdd", global::System.Globalization.CultureInfo.InvariantCulture);
        system.FileSystem.AddFile($@"C:\ProgramData\Uninstaller\logs\app-{today}.log",
            $"started by {User.ToUpperInvariant()} on pc1\nfile C:\\users\\{User.ToLowerInvariant()}\\AppData\\x sid {system.Environment.CurrentUserSid}\n" +
            "escaped C:\\\\Users\\\\\\u0415\\u0432\\u0433\\u0435\\u043d\\u0438\\u0439\\\\y other C:\\Users\\Olga\\z\n");
        var journal = Substitute.For<IJournal>();
        journal.ReadAsync(default, default, Ct).ReturnsForAnyArgs(new JournalReadResult(
            [new JournalRecord(time.GetUtcNow(), "RemovalStarted", new JournalEntry(JournalActionKind.RemovalStarted, JournalResult.Ok)
            {
                Target = new JournalTarget(JournalTargetType.FileSystem, Profile + @"\a.txt", null, null),
            })], 0, []));
        var data = new DataDirectory(system.FileSystem, system.Environment, time, NullLogger<DataDirectory>.Instance);
        var logs = await new ReportCollector(system.FileSystem, data, journal, time).CollectAsync(Ct);

        var package = ReportPackager.Build(
            new ReportContent($"{User} на PC1: не удаляется из {Profile}", $@"Finding {Profile}\AppData\Roaming\app", logs, []), Masker(system), Ct);

        var entries = Unpack(package.Zip);
        Assert.Contains("journal.jsonl", entries.Keys);
        Assert.Contains($"app-{today}.log", entries.Keys);
        var all = string.Join('\n', entries.Values);
        foreach (var secret in new[] { User, "PC1", "Olga", system.Environment.CurrentUserSid, @"\u0415\u0432\u0433" })
        {
            Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("<user>", entries["journal.jsonl"], StringComparison.Ordinal);
        Assert.Contains("<pc>", entries["description.txt"], StringComparison.Ordinal);
        Assert.Contains("<sid>", all, StringComparison.Ordinal);
    }

    [Fact]
    public void F094_AC3_ShortNameOfTheProfileAndShortUserNamesAsWords()
    {
        var masker = new PersonalDataMasker(new ReportIdentity([@"C:\Users\JOHNDO~1"], ["Al"], null, null, []));

        Assert.Equal(@"<user>\Temp; Also <user> went", masker.Mask(@"c:\users\johndo~1\Temp; Also al went"));
    }

    [Theory]
    [InlineData(@"unins.exe /PASSWORD=Secret123 /S", @"unins.exe /PASSWORD=<secret> /S")]
    [InlineData("setup --token Secret123 --quiet", "setup --token <secret> --quiet")]
    [InlineData("x -license-key:Secret123", "x -license-key:<secret>")]
    [InlineData("x /pwd=\"Secret 123\"", "x /pwd=<secret>")]
    [InlineData("x \"/PASSWORD=Secret 123\" /S", "x \"/PASSWORD=<secret>\" /S")]
    [InlineData("""{"arguments":"/S /SERIAL=\"Secret 123\""}""", """{"arguments":"/S /SERIAL=<secret>"}""")]
    [InlineData("""{"apiKey":"Secret123"}""", """{"apiKey":"<secret>"}""")]
    [InlineData("""{"apiKey":"Secret\" with spaces","mode":"quiet"}""", """{"apiKey":"<secret>","mode":"quiet"}""")]
    [InlineData("""{"apiKey":"Secret\\","mode":"quiet"}""", """{"apiKey":"<secret>","mode":"quiet"}""")]
    [InlineData("""x /pwd="Secret\" with spaces" /S""", """x /pwd=<secret> /S""")]
    [InlineData("""{"arguments":"/pwd=\"Secret\\\" with spaces\" /S"}""", """{"arguments":"/pwd=<secret> /S"}""")]
    [InlineData("https://bob:Secret123@example.com/a?access_token=Secret123&v=2", "https://<secret>@example.com/a?access_token=<secret>&v=2")]
    [InlineData("/PASSWORD=P&ssw0rd /S", "/PASSWORD=<secret> /S")]
    [InlineData("/PASSWORD=ab<cd", "/PASSWORD=<secret>")]
    [InlineData("/PASSWORD=&<x /S", "/PASSWORD=<secret> /S")]
    [InlineData("/PASSWORD=it's /S", "/PASSWORD=<secret> /S")]
    [InlineData("command 'x.exe /PWD=abc' (FR-5).", "command 'x.exe /PWD=<secret>' (FR-5).")]
    [InlineData("PIDKEY=AAAA-BBBB SAPWD=x SQLSVCPASSWORD=y", "PIDKEY=<secret> SAPWD=<secret> SQLSVCPASSWORD=<secret>")]
    [InlineData("Lib, PublicKeyToken=abc", "Lib, PublicKeyToken=abc")]
    [InlineData("the key to it; bypass the author of the pass", "the key to it; bypass the author of the pass")]
    public void F094_FR4_SecretsOfCommandLinesAreCut(string text, string expected) =>
        Assert.Equal(expected, new PersonalDataMasker(new ReportIdentity([], [], null, null, [])).Mask(text));

    [Theory]
    [InlineData(@"C:\Users\OLGAPE~1\x", @"C:\Users\<user>\x")]
    [InlineData("file:///C:/Users/Olga%20Petrova/x", "file:///C:/Users/<user>/x")]
    [InlineData(@"PC1\Olga Petrova", @"<pc>\<user>")]
    [InlineData(@"D:\Users\Deleted\x and D:\Users\Gone", @"D:\Users\<user>\x and D:\Users\<user>")]
    [InlineData(@"C:\\Users\\EVGENI~1\\AppData", @"C:\\Users\\<user>\\AppData")]
    [InlineData(@"C:\Users\Public\a C:\Users\Default User\b HKEY_USERS\.DEFAULT", @"C:\Users\Public\a C:\Users\Default User\b HKEY_USERS\.DEFAULT")]
    [InlineData("%D0%95%D0%B2%D0%B3%D0%B5%D0%BD%D0%B8%D0%B9 Olga%20Petrova", "<user> <user>")]
    public void F094_AC3_ShortNamesUrlsAndOtherProfiles(string text, string expected)
    {
        var system = System();
        system.FileSystem.AddDirectory(@"C:\Users\Olga Petrova");

        Assert.Equal(expected, Masker(system).Mask(text));
    }

    [Fact]
    public void F094_AC3_TheShortNameOfTheOwnProfileComesFromTemp()
    {
        var system = System();
        system.Environment.SetVariable("TEMP", @"C:\Users\EVGENI~1\AppData\Local\Temp");

        Assert.Equal("<user> made it", Masker(system).Mask("EVGENI~1 made it"));
    }

    [Fact]
    public async Task F094_AC5_ALargeLogIsCutAtALineStartAndKeepsTheLastLine()
    {
        var system = System();
        var time = TestClock.Create();
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime).ToString("yyyyMMdd", global::System.Globalization.CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        for (var i = 0; text.Length < 9 * 1024 * 1024; i++)
        {
            text.Append("line ").Append(i).Append(" of the log ").Append('x', 80).Append(" end\n");
        }

        system.FileSystem.AddFile($@"C:\ProgramData\Uninstaller\logs\app-{today}.log", text.Append("the last line\n").ToString());
        var journal = Substitute.For<IJournal>();
        journal.ReadAsync(default, default, Ct).ReturnsForAnyArgs(JournalReadResult.Empty);
        var data = new DataDirectory(system.FileSystem, system.Environment, time, NullLogger<DataDirectory>.Instance);

        var lines = Assert.Single(await new ReportCollector(system.FileSystem, data, journal, time).CollectAsync(Ct)).Lines;

        Assert.StartsWith("line ", lines[0], StringComparison.Ordinal);
        Assert.EndsWith(" end", lines[0], StringComparison.Ordinal);
        Assert.Equal("the last line", lines[^1]);
        Assert.True(lines.Sum(l => l.Length + 1) <= 8 * 1024 * 1024);
    }

    [Fact]
    public void F094_AC5_TheZipFitsAndTheNewestLinesStay()
    {
        var random = new Random(1);
        var buffer = new byte[96];
        List<string> Lines(string tag) => [.. Enumerable.Range(0, 170_000).Select(i =>
        {
            random.NextBytes(buffer);
            return $"{tag} {i} {Convert.ToBase64String(buffer)}";
        })];
        var images = Enumerable.Range(0, 5).Select(_ =>
        {
            var data = new byte[1_200_000];
            random.NextBytes(data);
            return new ReportImage(data, "png");
        }).ToList();

        var package = ReportPackager.Build(
            new ReportContent("x", "y", [new ReportLog("logs/app.log", Lines("log")), new ReportLog("journal.jsonl", Lines("journal"))], images),
            new PersonalDataMasker(new ReportIdentity([], [], null, null, [])), Ct);

        Assert.True(package.Zip.Length <= ReportPackager.MaxZipBytes);
        var entries = Unpack(package.Zip);
        Assert.Contains("log 169999 ", entries["app.log"], StringComparison.Ordinal);
        Assert.Contains("journal 169999 ", entries["journal.jsonl"], StringComparison.Ordinal);
        Assert.DoesNotContain("log 0 ", entries["app.log"], StringComparison.Ordinal);
        Assert.Equal(5, entries.Keys.Count(k => k.StartsWith("screenshot-", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null, "", SendStatus.NoConnection)]
    [InlineData(429, "", SendStatus.TooMany)]
    [InlineData(500, "", SendStatus.Refused)]
    [InlineData(302, "", SendStatus.Refused)]
    [InlineData(200, "<html>", SendStatus.Refused)]
    [InlineData(201, """{"id":"R-20260101-abc123"}""", SendStatus.Sent)]
    public async Task F094_AC6_AnswersOfTheReceiver(int? status, string body, SendStatus expected)
    {
        var transport = Substitute.For<IReportTransport>();
        transport.PostAsync(default!, default, default!, Ct)
            .ReturnsForAnyArgs(status is { } code ? new ReportResponse(code, body) : null);
        var sender = new ReportSender(transport, ReportConfig.Create("https://receiver.example.com/report", "1.0.2+abc"));

        var result = await sender.SendAsync(new ReportPackage([1], []), "привет", Ct);

        Assert.Equal(expected, result.Status);
        await transport.Received(1).PostAsync(Arg.Any<Uri>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(h => h["X-Report-Version"] == "1.0.2" && h["X-Report-Description"] == Uri.EscapeDataString("привет")),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://receiver.example.com/report")]
    public async Task F094_FR5_WithoutASecureAddressNothingIsSent(string url)
    {
        var transport = Substitute.For<IReportTransport>();
        var sender = new ReportSender(transport, ReportConfig.Create(url, "1.0.0"));

        Assert.False(sender.IsAvailable);
        Assert.Equal(SendStatus.Unavailable, (await sender.SendAsync(new ReportPackage([1], []), "x", Ct)).Status);
        Assert.Empty(transport.ReceivedCalls());
    }
}
