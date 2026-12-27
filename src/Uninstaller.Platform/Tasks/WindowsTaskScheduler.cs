using System.Collections;
using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;

namespace Uninstaller.Platform.Tasks;

/// <summary>
/// Task Scheduler 2.0 (COM "Schedule.Service", late bound) — F-033 READS ONLY (this file; the writes of F-051 are in WindowsTaskScheduler.Write.cs): Connect, GetFolder(s), GetTasks (hidden ones too),
/// Definition.Actions. A task is never run, enabled, disabled, changed or removed; an action is never executed. The constructor
/// touches nothing. A task or folder that cannot be read is its own entry, the rest are read; the folder depth is limited.
/// A COM object is passed to a method as <c>object</c>: a call with a <c>dynamic</c> argument is bound anew for every COM object
/// (about 0.5 ms each), which made the pass over all tasks four times slower.
/// </summary>
internal sealed partial class WindowsTaskScheduler : ITaskScheduler
{
    private const string ProgId = "Schedule.Service";
    private const int MaxDepth = 32;
    private const int EnumHidden = 1; // TASK_ENUM_HIDDEN
    private const int ActionExec = 0; // TASK_ACTION_EXEC
    private const int ActionComHandler = 5;
    private const int ActionSendEmail = 6;
    private const int ActionShowMessage = 7;
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    public Task<IReadOnlyList<ScheduledTaskRead>> GetTasksAsync(CancellationToken ct) => Task.Run(() => ReadAll(ct), ct);

    public Task<ScheduledTaskDefinition?> GetTaskAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadOne(path, ct), ct);
    }

    private static IReadOnlyList<ScheduledTaskRead> ReadAll(CancellationToken ct)
    {
        var service = Connect();
        try
        {
            var result = new List<ScheduledTaskRead>();
            Walk((object)service.GetFolder("\\"), 0, result, ct);
            return result;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, "\\");
        }
        finally
        {
            Release((object)service);
        }
    }

    private static ScheduledTaskDefinition? ReadOne(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var service = Connect();
        try
        {
            dynamic? task = null;
            dynamic? root = null;
            try
            {
                root = service.GetFolder("\\");
                task = root.GetTask(path);
                return Define((object)task);
            }
            catch (Exception e) when (IsComFailure(e) && e.HResult is HResultFileNotFound or HResultPathNotFound)
            {
                return null;
            }
            catch (Exception e) when (IsComFailure(e))
            {
                throw Map(e, path);
            }
            finally
            {
                Release((object?)task);
                Release((object?)root);
            }
        }
        finally
        {
            Release((object)service);
        }
    }

    private static dynamic Connect()
    {
        try
        {
            var type = Type.GetTypeFromProgID(ProgId) ?? throw NativeErrorMapper.Create(IoErrorKind.NotFound, ProgId, "The Task Scheduler is not available.");
            dynamic service = Activator.CreateInstance(type) ?? throw NativeErrorMapper.Create(IoErrorKind.Other, ProgId, "The Task Scheduler cannot be created.");
            service.Connect();
            return service;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, ProgId);
        }
    }

    private static void Walk(object comFolder, int depth, List<ScheduledTaskRead> result, CancellationToken ct)
    {
        dynamic folder = comFolder;
        try
        {
            ct.ThrowIfCancellationRequested();
            string folderPath = folder.Path;
            try
            {
                object tasks = folder.GetTasks(EnumHidden);
                try
                {
                    foreach (object task in (IEnumerable)tasks)
                    {
                        ct.ThrowIfCancellationRequested();
                        result.Add(ReadEntry(task));
                    }
                }
                finally
                {
                    Release(tasks);
                }
            }
            catch (Exception e) when (IsComFailure(e))
            {
                result.Add(new ScheduledTaskRead(folderPath, null, Map(e, folderPath).Kind));
            }

            if (depth >= MaxDepth)
            {
                result.Add(new ScheduledTaskRead(folderPath, null, IoErrorKind.InvalidPath)); // not silently skipped: the deeper tasks are "not checked"
                return;
            }

            object folders;
            try
            {
                folders = folder.GetFolders(0);
            }
            catch (Exception e) when (IsComFailure(e))
            {
                result.Add(new ScheduledTaskRead(folderPath, null, Map(e, folderPath).Kind));
                return;
            }

            try
            {
                foreach (object child in (IEnumerable)folders)
                {
                    try
                    {
                        Walk(child, depth + 1, result, ct);
                    }
                    catch (Exception e) when (IsComFailure(e))
                    {
                        // R1-1: one closed folder is its own entry, the others are read (FR-4).
                        result.Add(new ScheduledTaskRead(folderPath, null, Map(e, folderPath).Kind));
                    }
                }
            }
            finally
            {
                Release(folders);
            }
        }
        finally
        {
            Release(comFolder);
        }
    }

    private static ScheduledTaskRead ReadEntry(object task)
    {
        string path = string.Empty;
        try
        {
            path = ((dynamic)task).Path;
            return new ScheduledTaskRead(path, Define(task), null);
        }
        catch (Exception e) when (IsComFailure(e))
        {
            return new ScheduledTaskRead(path, null, Map(e, path).Kind);
        }
        finally
        {
            Release(task);
        }
    }

    private static ScheduledTaskDefinition Define(object comTask)
    {
        dynamic task = comTask;
        string path = task.Path;
        bool enabled = task.Enabled;
        dynamic definition = task.Definition;
        object? settings = null;
        object? collection = null;
        try
        {
            settings = definition.Settings;
            bool hidden = ((dynamic)settings!).Hidden;
            collection = definition.Actions;
            var actions = new List<ScheduledTaskAction>();
            foreach (object comAction in (IEnumerable)collection!)
            {
                try
                {
                    dynamic action = comAction;
                    int type = action.Type;
                    actions.Add(type switch
                    {
                        ActionExec => new ScheduledTaskAction(TaskActionKind.Exec, (string?)action.Path, (string?)action.Arguments, (string?)action.WorkingDirectory),
                        ActionComHandler => new ScheduledTaskAction(TaskActionKind.ComHandler),
                        ActionSendEmail => new ScheduledTaskAction(TaskActionKind.Email),
                        ActionShowMessage => new ScheduledTaskAction(TaskActionKind.Message),
                        _ => new ScheduledTaskAction(TaskActionKind.Other),
                    });
                }
                finally
                {
                    Release(comAction);
                }
            }

            return new ScheduledTaskDefinition(path, enabled, hidden, actions);
        }
        finally
        {
            Release(collection);
            Release(settings);
            Release((object)definition);
        }
    }

    /// <summary>R1-1: the dynamic COM binder turns an HRESULT into the matching .NET exception (E_ACCESSDENIED into UnauthorizedAccessException,
    /// file/path not found into FileNotFound/DirectoryNotFound), so every one of them is a failure of a COM call, as are binder and cast errors.</summary>
    private static bool IsComFailure(Exception e) =>
        e is COMException or UnauthorizedAccessException or IOException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static SystemIoException Map(Exception e, string target)
    {
        var kind = e.HResult switch
        {
            HResultAccessDenied => IoErrorKind.AccessDenied,
            HResultFileNotFound or HResultPathNotFound => IoErrorKind.NotFound,
            _ => IoErrorKind.Other,
        };
        return NativeErrorMapper.Create(kind, target, $"The Task Scheduler call failed (0x{e.HResult:X8}).", e.HResult);
    }

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            Marshal.FinalReleaseComObject(com);
        }
    }
}
