using System.Globalization;
using System.Text;
using System.Text.Json;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Localization;

/// <summary>F-005 AC-11 / FR-6: journal records made while the UI is Russian contain no UI string of either language.</summary>
[Collection(CultureCollection.Name)]
public sealed class JournalNoUiTextTests : IDisposable
{
    private readonly CultureScope _culture = new();

    public void Dispose() => _culture.Dispose();

    [Fact]
    public async Task AllKinds_UnderRussianUi_NoResourceTextInJournal_AC11()
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
        var clock = TestClock.Create(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var system = FakeSystem.CreateDefault(time: clock);
        var data = new DataDirectory(system.FileSystem, system.Environment, clock, new ListLogger<DataDirectory>());
        using var journal = new FileJournal(system.FileSystem, data, clock, new ListLogger<FileJournal>());
        var kinds = Enum.GetValues<JournalActionKind>().Where(k => k != JournalActionKind.Unknown).ToList();
        var results = Enum.GetValues<JournalResult>().Where(r => r != JournalResult.Unknown).ToArray();
        var types = Enum.GetValues<JournalTargetType>().Where(t => t != JournalTargetType.Unknown).ToArray();

        for (var i = 0; i < kinds.Count; i++)
        {
            var entry = new JournalEntry(kinds[i], results[i % results.Length])
            {
                OperationId = Guid.NewGuid(),
                Program = new JournalProgram("Discord", "1.0.9", "Discord Inc."),
                Target = new JournalTarget(types[i % types.Length], @"C:\Users\u\AppData\Roaming\discord", "Value", RegistryView.Registry64),
                Data = new Dictionary<string, string> { ["exitCode"] = "1641", ["reason"] = "expired", ["rule"] = "S-05" },
            };
            Assert.True((await journal.WriteAsync(entry, TestContext.Current.CancellationToken)).Succeeded);
        }

        var uiTexts = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.resx").Values
            .Concat(ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.ru.resx").Values)
            .ToHashSet(StringComparer.Ordinal);
        var lines = Encoding.UTF8.GetString(system.FileSystem.ReadAllBytes(@"C:\ProgramData\Uninstaller\journal\2026-12.jsonl"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var values = lines.SelectMany(line =>
        {
            using var document = JsonDocument.Parse(line);
            return Strings(document.RootElement).ToList();
        }).ToList();

        Assert.Equal(kinds.Count, lines.Length);
        Assert.DoesNotContain(values, uiTexts.Contains);
    }

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value).Prepend(p.Name)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };
}
