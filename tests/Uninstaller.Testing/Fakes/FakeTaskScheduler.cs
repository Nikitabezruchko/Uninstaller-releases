using System.Xml.Linq;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Controllable <see cref="ITaskScheduler"/> (S-17: nothing real is touched): scripted tasks with a full XML, unreadable paths, a list
/// failure, a gate; F-051: Delete/Register change only this memory and are recorded in <see cref="Calls"/> ("Delete:path", "Register:path").
/// </summary>
public sealed class FakeTaskScheduler : ITaskScheduler
{
    public const string Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    public const string Sddl = "O:BAG:SYD:(A;;FA;;;BA)";

    private readonly Lock _gate = new();
    private readonly List<ScheduledTaskDetails> _tasks = [];
    private readonly List<string> _calls = [];
    private TaskCompletionSource? _hold;

    public Exception? ListFailure { get; set; }

    /// <summary>Full paths of tasks that cannot be read (access denied).</summary>
    public ISet<string> Unreadable { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders that do not exist (a register into one answers FolderMissing).</summary>
    public ISet<string> MissingFolders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called right before a delete (cancel, change the task...).</summary>
    public Action<string>? OnDelete { get; set; }

    /// <summary>A delete that fails like the system (access denied).</summary>
    public IoErrorKind? DeleteFailure { get; set; }

    /// <summary>Called before every full read (path, number of the read of this path, from 1): lets a test change the task between two reads.</summary>
    public Action<string, int>? OnDetails { get; set; }

    private readonly Dictionary<string, int> _reads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The delete answers "done" but the task stays (a delete that did not work).</summary>
    public bool DeleteDoesNothing { get; set; }

    /// <summary>The created task is changed after the register (a partial restore).</summary>
    public Func<ScheduledTaskDetails, ScheduledTaskDetails>? AfterRegister { get; set; }

    public FakeTaskScheduler Add(string path, params ScheduledTaskAction[] actions) => Add(new ScheduledTaskDefinition(path, true, false, actions));

    public FakeTaskScheduler Add(ScheduledTaskDefinition task) => Add(Details(task));

    public FakeTaskScheduler Add(ScheduledTaskDetails task)
    {
        lock (_gate)
        {
            _tasks.RemoveAll(t => t.Definition.Path.Equals(task.Definition.Path, StringComparison.OrdinalIgnoreCase));
            _tasks.Add(task);
        }

        return this;
    }

    public FakeTaskScheduler Remove(string path)
    {
        lock (_gate)
        {
            _tasks.RemoveAll(t => t.Definition.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        }

        return this;
    }

    /// <summary>Changes the details of one task as they are read from now on.</summary>
    public FakeTaskScheduler Mutate(string path, Func<ScheduledTaskDetails, ScheduledTaskDetails> change)
    {
        lock (_gate)
        {
            var i = _tasks.FindIndex(t => t.Definition.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            _tasks[i] = change(_tasks[i]);
        }

        return this;
    }

    /// <summary>Changes the definition (the actions) AND the XML that goes with it, as a real change of the task would.</summary>
    public FakeTaskScheduler MutateDefinition(string path, Func<ScheduledTaskDefinition, ScheduledTaskDefinition> change) =>
        Mutate(path, d => d with { Definition = change(d.Definition), Xml = XmlOf(change(d.Definition)) });

    public ScheduledTaskDetails? Find(string path)
    {
        lock (_gate)
        {
            return _tasks.FirstOrDefault(t => t.Definition.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        }
    }

    public static ScheduledTaskAction Exec(string path, string? arguments = null, string? workingDirectory = null) =>
        new(TaskActionKind.Exec, path, arguments, workingDirectory);

    /// <summary>Details as the scheduler would give them for a plain task (a logon trigger, the user's account, no password).</summary>
    public static ScheduledTaskDetails Details(ScheduledTaskDefinition definition) => new(definition, XmlOf(definition), Sddl, true, false, []);

    /// <summary>The XML of a task: the same definition always gives the same text.</summary>
    public static string XmlOf(ScheduledTaskDefinition definition, string triggers = "<LogonTrigger><Enabled>true</Enabled></LogonTrigger>", string logonType = "InteractiveToken", bool startWhenAvailable = false)
    {
        XNamespace ns = Ns;
        var actions = new XElement(ns + "Actions", new XAttribute("Context", "Author"), definition.Actions.Select(a => a.Kind == TaskActionKind.Exec
            ? new XElement(ns + "Exec", new XElement(ns + "Command", a.Path), a.Arguments is null ? null : new XElement(ns + "Arguments", a.Arguments),
                a.WorkingDirectory is null ? null : new XElement(ns + "WorkingDirectory", a.WorkingDirectory))
            : new XElement(ns + "ComHandler", new XElement(ns + "ClassId", "{00000000-0000-0000-0000-000000000001}"))));
        var task = new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "URI", definition.Path)),
            new XElement(ns + "Triggers", XElement.Parse($"<x xmlns=\"{Ns}\">{triggers}</x>").Elements()),
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                new XElement(ns + "UserId", "S-1-5-21-1-2-3-1001"), new XElement(ns + "LogonType", logonType))),
            new XElement(ns + "Settings", new XElement(ns + "Enabled", definition.Enabled ? "true" : "false"),
                new XElement(ns + "Hidden", definition.Hidden ? "true" : "false"), startWhenAvailable ? new XElement(ns + "StartWhenAvailable", "true") : null),
            actions);
        return task.ToString(SaveOptions.DisableFormatting);
    }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public void Hold()
    {
        lock (_gate)
        {
            _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.TrySetResult();
        }
    }

    public async Task<IReadOnlyList<ScheduledTaskRead>> GetTasksAsync(CancellationToken ct)
    {
        await Gate(nameof(GetTasksAsync), ct);
        if (ListFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return [.. _tasks.Select(t => Unreadable.Contains(t.Definition.Path)
                ? new ScheduledTaskRead(t.Definition.Path, null, IoErrorKind.AccessDenied)
                : new ScheduledTaskRead(t.Definition.Path, t.Definition, null))];
        }
    }

    public async Task<ScheduledTaskDefinition?> GetTaskAsync(string path, CancellationToken ct)
    {
        await Gate($"{nameof(GetTaskAsync)}:{path}", ct);
        if (Unreadable.Contains(path))
        {
            throw new SystemIoException(IoErrorKind.AccessDenied, path, "The task cannot be read.");
        }

        return Find(path)?.Definition;
    }

    public async Task<ScheduledTaskDetails?> GetTaskDetailsAsync(string path, CancellationToken ct)
    {
        await Gate($"Details:{path}", ct);
        int number;
        lock (_gate)
        {
            number = _reads[path] = _reads.GetValueOrDefault(path) + 1;
        }

        OnDetails?.Invoke(path, number);
        if (Unreadable.Contains(path))
        {
            throw new SystemIoException(IoErrorKind.AccessDenied, path, "The task cannot be read.");
        }

        return Find(path);
    }

    public async Task<TaskDeleteResult> DeleteAsync(string path, CancellationToken ct)
    {
        await Gate($"Delete:{path}", ct);
        OnDelete?.Invoke(path);
        if (DeleteFailure is { } kind)
        {
            throw new SystemIoException(kind, path, "The task cannot be deleted.");
        }

        if (Find(path) is null)
        {
            return TaskDeleteResult.NotFound;
        }

        if (!DeleteDoesNothing)
        {
            Remove(path);
        }

        return TaskDeleteResult.Deleted;
    }

    public async Task<TaskRegisterResult> RegisterAsync(string path, string xml, string? securityDescriptor, CancellationToken ct)
    {
        await Gate($"Register:{path}", ct);
        var cut = path.LastIndexOf('\\');
        if (MissingFolders.Contains(cut == 0 ? "\\" : path[..cut]))
        {
            return TaskRegisterResult.FolderMissing;
        }

        if (Find(path) is not null)
        {
            return TaskRegisterResult.AlreadyExists;
        }

        var root = XDocument.Parse(xml).Root!;
        XNamespace ns = Ns;
        var actions = root.Element(ns + "Actions")!.Elements(ns + "Exec")
            .Select(e => new ScheduledTaskAction(TaskActionKind.Exec, e.Element(ns + "Command")?.Value, e.Element(ns + "Arguments")?.Value, e.Element(ns + "WorkingDirectory")?.Value))
            .ToList();
        var settings = root.Element(ns + "Settings");
        var definition = new ScheduledTaskDefinition(path, settings?.Element(ns + "Enabled")?.Value != "false", settings?.Element(ns + "Hidden")?.Value == "true", actions);
        var created = new ScheduledTaskDetails(definition, xml, securityDescriptor, true, false, []);
        Add(AfterRegister?.Invoke(created) ?? created);
        return TaskRegisterResult.Created;
    }

    private async Task Gate(string call, CancellationToken ct)
    {
        Task? hold;
        lock (_gate)
        {
            _calls.Add(call);
            hold = _hold?.Task;
        }

        ct.ThrowIfCancellationRequested();
        if (hold is not null)
        {
            await hold.WaitAsync(ct);
        }
    }
}
