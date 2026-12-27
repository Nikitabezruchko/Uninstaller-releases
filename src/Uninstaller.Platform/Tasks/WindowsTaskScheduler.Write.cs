using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;

namespace Uninstaller.Platform.Tasks;

// F-051. Reads ONE task in full and deletes / creates ONE task. Never Run, RunEx, Stop, the Enabled setter, CreateFolder, DeleteFolder;
// a password is never read or passed. The callers (TaskQuarantine, TaskRestore) check everything first; not run in tests (S-17).
internal sealed partial class WindowsTaskScheduler
{
    private const int TaskCreate = 2; // TASK_CREATE: fails when the task exists, never replaces
    private const int LogonNone = 0; // TASK_LOGON_NONE: the principal and the logon type come from the XML
    private const int StateQueued = 2; // TASK_STATE_QUEUED
    private const int StateRunning = 4; // TASK_STATE_RUNNING
    private const int SecurityInfoAll = 1 | 2 | 4; // OWNER | GROUP | DACL
    private const int HResultAlreadyExists = unchecked((int)0x800700B7);
    private const int HResultFileExists = unchecked((int)0x80070050);

    public Task<ScheduledTaskDetails?> GetTaskDetailsAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadDetails(path, ct), ct);
    }

    public Task<TaskDeleteResult> DeleteAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => Delete(path, ct), ct);
    }

    public Task<TaskRegisterResult> RegisterAsync(string path, string xml, string? securityDescriptor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        return Task.Run(() => Register(path, xml, securityDescriptor, ct), ct);
    }

    /// <summary>"\Vendor\Task" → ("\Vendor", "Task"); "\Task" → ("\", "Task"). Anything else is refused (never a wildcard or a relative path).</summary>
    private static (string Folder, string Name) Split(string path)
    {
        var cut = path.LastIndexOf('\\');
        if (cut < 0 || cut == path.Length - 1 || path[0] != '\\' || path.Contains('*', StringComparison.Ordinal) || path.Contains('?', StringComparison.Ordinal))
        {
            throw NativeErrorMapper.Create(IoErrorKind.InvalidPath, path, "Not a full path of a task.");
        }

        return (cut == 0 ? "\\" : path[..cut], path[(cut + 1)..]);
    }

    private static ScheduledTaskDetails? ReadDetails(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (folderPath, name) = Split(path);
        var service = Connect();
        dynamic? folder = null;
        dynamic? task = null;
        try
        {
            folder = service.GetFolder(folderPath);
            task = folder.GetTask(name);
            var definition = Define((object)task);
            var unrestorable = new List<string>();
            string xml = task.Xml;

            string? sddl = null;
            try
            {
                sddl = task.GetSecurityDescriptor(SecurityInfoAll);
            }
            catch (Exception e) when (IsComFailure(e))
            {
                unrestorable.Add("Unreadable:SecurityDescriptor");
            }

            if (string.IsNullOrEmpty(sddl) && !unrestorable.Contains("Unreadable:SecurityDescriptor"))
            {
                unrestorable.Add("Unreadable:SecurityDescriptor");
            }

            int state = task.State;
            return new ScheduledTaskDetails(definition, xml, sddl, AccountResolved((object)task), state is StateQueued or StateRunning, unrestorable);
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
            Release((object?)folder);
            Release((object)service);
        }
    }

    /// <summary>The account of the principal exists on this machine (a name or a SID that translates). Anything unclear is "no".</summary>
    private static bool AccountResolved(object task)
    {
        dynamic? definition = null;
        dynamic? principal = null;
        try
        {
            definition = ((dynamic)task).Definition;
            principal = definition.Principal;
            string? id = (string?)principal.UserId;
            if (string.IsNullOrWhiteSpace(id))
            {
                id = (string?)principal.GroupId;
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            if (id.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            {
                _ = new SecurityIdentifier(id).Translate(typeof(NTAccount));
            }
            else
            {
                _ = new NTAccount(id).Translate(typeof(SecurityIdentifier));
            }

            return true;
        }
        catch (Exception e) when (IsComFailure(e) || e is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return false;
        }
        finally
        {
            Release((object?)principal);
            Release((object?)definition);
        }
    }

    private static TaskDeleteResult Delete(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (folderPath, name) = Split(path);
        var service = Connect();
        dynamic? folder = null;
        try
        {
            folder = service.GetFolder(folderPath);
            folder.DeleteTask(name, 0); // the task only: never DeleteFolder
            return TaskDeleteResult.Deleted;
        }
        catch (Exception e) when (IsComFailure(e) && e.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return TaskDeleteResult.NotFound;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, path);
        }
        finally
        {
            Release((object?)folder);
            Release((object)service);
        }
    }

    private static TaskRegisterResult Register(string path, string xml, string? securityDescriptor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (folderPath, name) = Split(path);
        var service = Connect();
        dynamic? folder = null;
        try
        {
            try
            {
                folder = service.GetFolder(folderPath); // the original folder must exist: a restore never creates one
            }
            catch (Exception e) when (IsComFailure(e) && e.HResult is HResultFileNotFound or HResultPathNotFound)
            {
                return TaskRegisterResult.FolderMissing;
            }

            // TASK_CREATE: an existing task is an error, never replaced. The principal comes from the XML; no password, nothing is run.
            object registered = folder.RegisterTask(name, xml, TaskCreate, null, null, LogonNone, securityDescriptor);
            Release(registered);
            return TaskRegisterResult.Created;
        }
        catch (Exception e) when (IsComFailure(e) && e.HResult is HResultAlreadyExists or HResultFileExists)
        {
            return TaskRegisterResult.AlreadyExists;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, path);
        }
        finally
        {
            Release((object?)folder);
            Release((object)service);
        }
    }
}
