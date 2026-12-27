using System.Globalization;
using System.Text;
using System.Xml;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>The content of a copy: the task path, the XML definition exactly as read, the access rights (SDDL).</summary>
internal sealed record TaskCopy(string Path, string Xml, string? SecurityDescriptor);

/// <summary>
/// F-051 FR-2: the copy of a task in tasks\&lt;n&gt;.xml. An envelope around the XML definition of the task, stored as text (verbatim, so
/// "the copy reads back" is a comparison of strings) with the SDDL of the task. No password exists in it. The same bytes are produced
/// for the same task.
/// </summary>
internal static class TaskBackup
{
    public const int Schema = 1;
    private const string Root = "UninstallerTaskBackup";

    public static byte[] Encode(ScheduledTaskDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        return Encode(new TaskCopy(details.Definition.Path, details.Xml, details.SecurityDescriptor));
    }

    public static byte[] Encode(TaskCopy copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        using var stream = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            NewLineHandling = NewLineHandling.Entitize,
            CheckCharacters = false,
        };
        using (var writer = XmlWriter.Create(stream, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement(Root);
            writer.WriteAttributeString("schema", Schema.ToString(CultureInfo.InvariantCulture));
            writer.WriteElementString("Path", copy.Path);
            if (copy.SecurityDescriptor is not null)
            {
                writer.WriteElementString("SecurityDescriptor", copy.SecurityDescriptor);
            }

            writer.WriteElementString("Task", copy.Xml);
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return stream.ToArray();
    }

    /// <summary>Null when the content is not a copy of this schema (damaged, other schema, missing parts).</summary>
    public static TaskCopy? Decode(ReadOnlySpan<byte> content)
    {
        try
        {
            using var stream = new MemoryStream(content.ToArray());
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CheckCharacters = false });
            if (!reader.ReadToFollowing(Root) || reader.GetAttribute("schema") != Schema.ToString(CultureInfo.InvariantCulture))
            {
                return null;
            }

            string? path = null, sddl = null, xml = null;
            reader.Read();
            while (reader.NodeType != XmlNodeType.EndElement && !reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    reader.Read();
                    continue;
                }

                var name = reader.Name;
                var value = reader.ReadElementContentAsString();
                switch (name)
                {
                    case "Path":
                        path = value;
                        break;
                    case "SecurityDescriptor":
                        sddl = value;
                        break;
                    case "Task":
                        xml = value;
                        break;
                    default:
                        return null;
                }
            }

            return string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(xml) ? null : new TaskCopy(path, xml, sddl);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>The copy is exactly what was written for <paramref name="expected"/>: reads, is of this schema, encodes to the same bytes.</summary>
    public static bool Matches(ReadOnlySpan<byte> content, ScheduledTaskDetails expected) =>
        Decode(content) is { } read && Encode(read).AsSpan().SequenceEqual(Encode(expected));

    /// <summary>
    /// What differs between the copy and the task as it is now (FR-5): the sections that decide what the task does (triggers, principal,
    /// settings with the enabled state, actions) and the rights. Metadata the scheduler rewrites on its own (registration date) is not compared.
    /// </summary>
    public static IReadOnlyList<string> Differences(TaskCopy copy, ScheduledTaskDetails actual)
    {
        var found = new List<string>();
        var before = TaskXml.Parse(copy.Xml);
        var after = TaskXml.Parse(actual.Xml);
        if (before is null || after is null || before.Sections != after.Sections)
        {
            found.Add("Definition");
        }

        if (!string.Equals(copy.SecurityDescriptor, actual.SecurityDescriptor, StringComparison.Ordinal))
        {
            found.Add("SecurityDescriptor");
        }

        return found;
    }
}
