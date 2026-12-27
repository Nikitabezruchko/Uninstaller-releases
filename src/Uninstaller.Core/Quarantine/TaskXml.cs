using System.Xml;
using System.Xml.Linq;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>What F-051 needs to know about the XML definition of a task. <see cref="Sections"/> is the canonical text of the parts that decide what a task does.</summary>
/// <param name="Actions">The Exec actions in order.</param>
/// <param name="AllExec">Every element of Actions is an Exec action (no COM handler, e-mail, message).</param>
/// <param name="NeedsPassword">A principal logs on with a password (or "token or password"): a copy cannot recreate it.</param>
/// <param name="CatchUpTrigger">StartWhenAvailable with a time or calendar trigger: once created, the scheduler may run a missed start at once (FR-3). Independent of the clock.</param>
/// <param name="HasRegistrationTrigger">Creating the task would start its actions at once (FR-3).</param>
internal sealed record TaskXmlInfo(IReadOnlyList<ScheduledTaskAction> Actions, bool AllExec, bool NeedsPassword, bool HasRegistrationTrigger, bool CatchUpTrigger, string Sections);

/// <summary>F-051: reads the XML of a task. Never resolves anything external (no DTD, no resolver); text that does not read is null.</summary>
internal static class TaskXml
{
    private static readonly string[] SectionNames = ["Triggers", "Principals", "Settings", "Actions"];

    public static TaskXmlInfo? Parse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true, IgnoreComments = true };
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, settings);
            var root = XDocument.Load(reader).Root;
            if (root is null || root.Name.LocalName != "Task" || Child(root, "Actions") is not { } actions)
            {
                return null;
            }

            var list = new List<ScheduledTaskAction>();
            var allExec = true;
            foreach (var element in actions.Elements())
            {
                if (element.Name.LocalName == "Exec")
                {
                    list.Add(new(TaskActionKind.Exec, Child(element, "Command")?.Value, Child(element, "Arguments")?.Value, Child(element, "WorkingDirectory")?.Value));
                }
                else
                {
                    allExec = false;
                }
            }

            var registration = Child(root, "Triggers")?.Elements().Any(e => e.Name.LocalName == "RegistrationTrigger") ?? false;
            var triggers = Child(root, "Triggers")?.Elements().Select(e => e.Name.LocalName).ToList() ?? [];
            var catchUp = string.Equals(Child(Child(root, "Settings") ?? root, "StartWhenAvailable")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
                && triggers.Any(t => t is "TimeTrigger" or "CalendarTrigger");
            var needsPassword = (Child(root, "Principals")?.Elements().Where(e => e.Name.LocalName == "Principal") ?? [])
                .Select(p => Child(p, "LogonType")?.Value.Trim())
                .Any(t => string.Equals(t, "Password", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "InteractiveTokenOrPassword", StringComparison.OrdinalIgnoreCase));
            var sections = string.Join("\n", SectionNames.Select(n => Child(root, n)?.ToString(SaveOptions.DisableFormatting) ?? string.Empty));
            return new(list, allExec, needsPassword, registration, catchUp, sections);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
}
