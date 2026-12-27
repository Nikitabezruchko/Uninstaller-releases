using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Uninstaller.Core.Diagnostics;

/// <summary>Text of one record (F-086 FR-2): "2026-12-07 10:15:30.123 +02:00 [Information] Category (1001 Name) message".</summary>
internal static class LogRecordFormatter
{
    private const string Indent = "    ";

    /// <summary>One line, plus one line per line of the exception text. No line contains '\r' or '\n'.</summary>
    public static IReadOnlyList<string> Format(
        DateTimeOffset time, LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"{time:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {category}{EventText(eventId)} {SingleLine(message)}");
        if (exception is null)
        {
            return [header];
        }

        var lines = new List<string>(8) { header };
        foreach (var line in exception.ToString().Split('\n'))
        {
            lines.Add(Indent + line.TrimEnd('\r'));
        }

        return lines;
    }

    private static string EventText(EventId eventId)
    {
        if (eventId.Id == 0 && eventId.Name is null)
        {
            return string.Empty;
        }

        return eventId.Name is { Length: > 0 } name
            ? string.Create(CultureInfo.InvariantCulture, $" ({eventId.Id} {SingleLine(name)})")
            : string.Create(CultureInfo.InvariantCulture, $" ({eventId.Id})");
    }

    private static string SingleLine(string text) =>
        text.AsSpan().IndexOfAny('\r', '\n') < 0 ? text : text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
}
