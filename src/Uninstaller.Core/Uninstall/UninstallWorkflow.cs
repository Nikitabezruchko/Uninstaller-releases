using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-054: uninstalling. Hands out at most one active <see cref="UninstallSession"/> at a time (FR-1); the session frees the
/// slot when it reaches its summary or is disposed. Pluggable steps run in their registration order (FR-6, NFR-4).
/// </summary>
public sealed class UninstallWorkflow
{
    private UninstallSession? _active;

    /// <exception cref="ArgumentException">A pluggable step id is empty, duplicated or one of the built-in ids.</exception>
    public UninstallWorkflow(IEnumerable<INativeUninstallMethod> methods, IEnumerable<IUninstallStep> steps,
        IAnchorService anchors, ICatalogRefresh catalog, ILeftoverScanner scanner, IRemovalExecutor executor,
        IJournal journal, TimeProvider time, ILogger<UninstallWorkflow> log, ISettingsStore? settings = null, IFileSystem? files = null,
        ForcedUninstallGuard? forced = null, IAdditionalTargetPlanner? library = null)
    {
        ArgumentNullException.ThrowIfNull(methods);
        ArgumentNullException.ThrowIfNull(steps);
        Methods = [.. methods];
        Plugins = [.. steps];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in Plugins)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || WorkflowStep.BuiltInIds.Contains(step.Id) || !seen.Add(step.Id))
            {
                throw new ArgumentException($"The uninstall step id '{step.Id}' is empty, duplicated or reserved.", nameof(steps));
            }
        }

        Anchors = anchors ?? throw new ArgumentNullException(nameof(anchors));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        Executor = executor ?? throw new ArgumentNullException(nameof(executor));
        Journal = journal ?? throw new ArgumentNullException(nameof(journal));
        Time = time ?? throw new ArgumentNullException(nameof(time));
        Log = log ?? throw new ArgumentNullException(nameof(log));
        Settings = settings;
        Files = files;
        Forced = forced;
        Library = library;
    }

    public bool IsActive => Volatile.Read(ref _active) is not null;

    internal ImmutableArray<INativeUninstallMethod> Methods { get; }

    internal ImmutableArray<IUninstallStep> Plugins { get; }

    internal IAnchorService Anchors { get; }

    internal ICatalogRefresh Catalog { get; }

    internal ILeftoverScanner Scanner { get; }

    internal IRemovalExecutor Executor { get; }

    internal IJournal Journal { get; }

    internal TimeProvider Time { get; }

    internal ILogger Log { get; }

    /// <summary>F-055: the threshold of the permanent deletion; without it the question is never asked (quarantine only).</summary>
    internal ISettingsStore? Settings { get; }

    /// <summary>F-055 / S1-1: reads the identity of the selected files when the question is asked; without it nothing is deleted permanently.</summary>
    internal IFileSystem? Files { get; }

    /// <summary>F-057 FR-2: without it a forced request is refused (fail-closed).</summary>
    internal ForcedUninstallGuard? Forced { get; }

    /// <summary>F-069: chooses the additional targets (games of a launcher) in the preparation; without it there are none.</summary>
    internal IAdditionalTargetPlanner? Library { get; }

    /// <summary>FR-1: null if a session is active (no side effects). Synchronous, no I/O.</summary>
    public UninstallSession? TryStart(UninstallRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Program);
        ArgumentNullException.ThrowIfNull(request.Snapshot);
        ArgumentNullException.ThrowIfNull(request.Interaction);
        var session = new UninstallSession(this, request);
        if (Interlocked.CompareExchange(ref _active, session, null) is not null)
        {
            Log.LogWarning("An uninstall workflow is already active; the start for {Program} is refused.", request.Program.Id);
            session.Abandon();
            return null;
        }

        return session;
    }

    internal void Release(UninstallSession session) => Interlocked.CompareExchange(ref _active, null, session);
}
